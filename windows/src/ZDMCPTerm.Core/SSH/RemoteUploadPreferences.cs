using System.Text.Json;
using System.Text.Json.Nodes;
using ZDMCPTerm.Core.Storage;

namespace ZDMCPTerm.Core.SSH;

/// <summary>What happens with the remote paths once an upload finishes (macOS <c>AfterUploadAction</c>, same raw values).</summary>
public enum AfterUploadAction
{
    PasteInTerminal,
    CopyToClipboard,
    Both,
    Nothing,
}

public static class AfterUploadActions
{
    public static readonly IReadOnlyList<AfterUploadAction> All =
        [AfterUploadAction.PasteInTerminal, AfterUploadAction.CopyToClipboard, AfterUploadAction.Both, AfterUploadAction.Nothing];

    public static bool Pastes(this AfterUploadAction action) => action is AfterUploadAction.PasteInTerminal or AfterUploadAction.Both;

    public static bool Copies(this AfterUploadAction action) => action is AfterUploadAction.CopyToClipboard or AfterUploadAction.Both;

    /// <summary>The macOS raw value (<c>pasteInTerminal</c>, …).</summary>
    public static string RawValue(this AfterUploadAction action) => action switch
    {
        AfterUploadAction.CopyToClipboard => "copyToClipboard",
        AfterUploadAction.Both => "both",
        AfterUploadAction.Nothing => "nothing",
        _ => "pasteInTerminal",
    };

    public static AfterUploadAction? FromRawValue(string? raw) => All.Cast<AfterUploadAction?>().FirstOrDefault(action => action!.Value.RawValue() == raw);

    /// <summary>The localization key of its title.</summary>
    public static string TitleKey(this AfterUploadAction action) => action switch
    {
        AfterUploadAction.CopyToClipboard => "upload.after.copy",
        AfterUploadAction.Both => "upload.after.both",
        AfterUploadAction.Nothing => "upload.after.nothing",
        _ => "upload.after.paste",
    };
}

/// <summary>
/// Remembers the upload choices (macOS keeps them in <c>UserDefaults</c>): what to do with the paths, and the last
/// folder used per terminal. Kept in <c>remote-upload.json</c> beside the workspace file; a file that does not read
/// counts as empty, and a write that fails is dropped, since these are only conveniences.
/// </summary>
public sealed class RemoteUploadPreferences(string path)
{
    public const string FileName = "remote-upload.json";

    public string Path { get; } = path;

    public AfterUploadAction AfterAction
    {
        get => AfterUploadActions.FromRawValue(Text(Read()["afterAction"])) ?? AfterUploadAction.PasteInTerminal;
        set => Update(root => root["afterAction"] = value.RawValue());
    }

    public string? LastDirectory(Guid profileId) =>
        Read()["directories"] is JsonObject directories && Text(directories[profileId.ToString("D").ToUpperInvariant()]) is { Length: > 0 } directory
            ? directory
            : null;

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public void SetLastDirectory(string directory, Guid profileId) => Update(root =>
    {
        if (root["directories"] is not JsonObject directories) root["directories"] = directories = [];
        directories[profileId.ToString("D").ToUpperInvariant()] = directory;
    });

    private JsonObject Read()
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(Path)) as JsonObject ?? [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return [];
        }
    }

    private void Update(Action<JsonObject> change)
    {
        var root = Read();
        try
        {
            change(root);
            if (System.IO.Path.GetDirectoryName(Path) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
            SecureFileWriter.WriteAtomic(System.Text.Encoding.UTF8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true })), Path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // A convenience: the upload goes on without it.
        }
    }
}
