namespace ZDMCPTerm.Core.MCP;

/// <summary>A JSON-RPC request id: an integer or a string.</summary>
public abstract record JSONRPCId
{
    private JSONRPCId()
    {
    }

    public sealed record Int(long Value) : JSONRPCId;

    public sealed record String(string Value) : JSONRPCId;

    public JSONValue ToJSONValue() => this switch
    {
        Int i => i.Value,
        String s => s.Value,
        _ => JSONValue.Null.Instance,
    };
}

/// <summary>Port of the macOS <c>JSONRPCRequest</c>.</summary>
public sealed record JSONRPCRequest(string Jsonrpc, JSONRPCId? Id, string Method, JSONValue? Params = null)
{
    /// <summary>
    /// A request body as the macOS app decodes it: one object (no batches) with string <c>jsonrpc</c> and
    /// <c>method</c> (any version is accepted); an <c>id</c> that is an integer (<c>1.0</c> and <c>1e3</c> count)
    /// or a string, with <c>null</c> or no id meaning a notification; <c>params</c> of any type, <c>null</c> meaning
    /// none. Other keys are ignored.
    /// </summary>
    /// <exception cref="FormatException">The body is not such a request.</exception>
    public static JSONRPCRequest Parse(ReadOnlySpan<byte> body)
    {
        if (JSONValue.Parse(body).ObjectValue is not { } members) throw new FormatException("a request is a JSON object");
        if (members.GetValueOrDefault("jsonrpc") is not JSONValue.String version) throw new FormatException("'jsonrpc' must be a string");
        if (members.GetValueOrDefault("method") is not JSONValue.String method) throw new FormatException("'method' must be a string");
        JSONRPCId? id = members.GetValueOrDefault("id") switch
        {
            null or JSONValue.Null => null,
            JSONValue.Int i => new JSONRPCId.Int(i.Value),
            JSONValue.String s => new JSONRPCId.String(s.Value),
            _ => throw new FormatException("'id' must be an integer or a string"),
        };
        var parameters = members.GetValueOrDefault("params") is { } value and not JSONValue.Null ? value : null;
        return new JSONRPCRequest(version.Value, id, method.Value, parameters);
    }
}

public sealed record JSONRPCErrorObject(int Code, string Message, JSONValue? Data = null);

/// <summary>Port of the macOS <c>JSONRPCResponse</c>: a result or an error.</summary>
public sealed record JSONRPCResponse
{
    public JSONRPCResponse(JSONRPCId? id, JSONValue result)
    {
        Id = id;
        Result = result;
    }

    public JSONRPCResponse(JSONRPCId? id, JSONRPCErrorObject error)
    {
        Id = id;
        Error = error;
    }

    public string Jsonrpc => "2.0";

    public JSONRPCId? Id { get; }

    public JSONValue? Result { get; }

    public JSONRPCErrorObject? Error { get; }

    /// <summary>The response object; as on macOS, a missing id, result, error or error data is left out (not <c>null</c>).</summary>
    public JSONValue ToJSONValue()
    {
        var members = new JSONObject { ["jsonrpc"] = Jsonrpc };
        if (Id is not null) members["id"] = Id.ToJSONValue();
        if (Result is not null) members["result"] = Result;
        if (Error is not null)
        {
            var error = new JSONObject { ["code"] = Error.Code, ["message"] = Error.Message };
            if (Error.Data is not null) error["data"] = Error.Data;
            members["error"] = error;
        }
        return members;
    }

    /// <summary>The body the HTTP server sends: compact, as the macOS server's <c>JSONEncoder</c> writes it.</summary>
    public string ToJson() => ToJSONValue().ToJson();
}

public static class MCPConstants
{
    public const string ProtocolVersion = "2025-03-26";
    public const string ServerName = "zdmcpterm";
    public const string ServerVersion = "1.4.0";
}
