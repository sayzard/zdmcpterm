using System.Text.Json.Serialization;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Localization;

namespace ZDMCPTerm.Core.Models;

[JsonConverter(typeof(StrictEnumConverter<MCPSecurityMode>))]
public enum MCPSecurityMode
{
    [JsonStringEnumMemberName("strict")] Strict,
    [JsonStringEnumMemberName("smart")] Smart,
    [JsonStringEnumMemberName("autoApprove")] AutoApprove,
}

public static class MCPSecurityModeText
{
    extension(MCPSecurityMode mode)
    {
        public string DisplayName => mode switch
        {
            MCPSecurityMode.Strict => L10n.Tr("security.mode.strict"),
            MCPSecurityMode.Smart => L10n.Tr("security.mode.smart"),
            _ => L10n.Tr("security.mode.auto"),
        };

        public string ShortName => mode switch
        {
            MCPSecurityMode.Strict => "Strict",
            MCPSecurityMode.Smart => "Smart",
            _ => "Auto",
        };
    }
}

/// <summary>The MCP approval policy. Every key is optional and falls back to its default, as on macOS.</summary>
public sealed record MCPSecurityPolicy
{
    [JsonPropertyName("mode")] public MCPSecurityMode Mode { get; init; } = MCPSecurityMode.Smart;
    [JsonPropertyName("approvalTimeoutSeconds")] public int ApprovalTimeoutSeconds { get; init; } = 60;
    [JsonPropertyName("temporaryApprovalMinutes")] public int TemporaryApprovalMinutes { get; init; } = 10;
    [JsonPropertyName("notifyOnApproval")] public bool NotifyOnApproval { get; init; } = true;
    [JsonPropertyName("customConfirmPatterns")] public ValueList<string> CustomConfirmPatterns { get; init; } = ValueList<string>.Empty;
    [JsonPropertyName("blockedPatterns")] public ValueList<string> BlockedPatterns { get; init; } = ValueList<string>.Empty;
    [JsonPropertyName("requireAuthToken")] public bool RequireAuthToken { get; init; } = true;
    [JsonPropertyName("serverPort")] public ushort ServerPort { get; init; } = 24580;
    [JsonPropertyName("autoStartServer")] public bool AutoStartServer { get; init; } = true;

    /// <summary>The built-in patterns Smart mode asks about (same patterns as macOS, .NET regex syntax compatible).</summary>
    public static readonly IReadOnlyList<(string Name, string Pattern)> DefaultDangerousPatterns =
    [
        ("Recursive Force Delete", @"\brm\s+[^\n]*-[a-zA-Z]*r[a-zA-Z]*f|\brm\s+[^\n]*-[a-zA-Z]*f[a-zA-Z]*r"),
        ("Privilege Escalation (sudo/su)", @"(?:^|[;&|]\s*)(sudo|su|doas)\b"),
        ("Filesystem Format (mkfs)", @"\bmkfs(?:\.[a-z0-9]+)?\b"),
        ("Raw Disk Write (dd)", @"\bdd\s+[^\n]*\bif="),
        ("System Power Control", @"\b(shutdown|reboot|halt|poweroff)\b"),
        ("World-Writable Recursive chmod", @"\bchmod\s+[^\n]*-R[^\n]*\b777\b"),
        ("Pipe Remote Script to Shell", @"\b(curl|wget)\b[^\n]*\|\s*(ba|z|da|k)?sh\b"),
        ("Git Force Push", @"\bgit\s+push\b[^\n]*(--force\b|-f\b|--force-with-lease\b)"),
        ("SQL Destructive DDL", @"(?i)\b(DROP|TRUNCATE)\s+(TABLE|DATABASE|SCHEMA)\b"),
        ("Kubernetes Delete", @"\bkubectl\s+delete\b"),
        ("Docker Destructive Action", @"\bdocker\s+(rm|rmi|system\s+prune|volume\s+rm)\b"),
        ("Kill All Processes", @"\b(killall|pkill\s+-9)\b"),
        ("Shell Eval / Encoded Execution", @"\beval\s+|\bbase64\s+(-d|--decode|-D)\b[^\n]*\|\s*(ba|z|da|k)?sh\b"),
        ("Interpreter One-Liner Execution", @"\b(python3?|perl|ruby|node|osascript)\s+(-c|-e)\b"),
        ("macOS Persistence / LaunchControl", @"\b(launchctl|crontab)\b|LaunchAgents|LaunchDaemons"),
        ("Git Hard Reset / Force Clean", @"\bgit\s+(reset\s+--hard|clean\s+-[a-zA-Z]*f)"),
    ];
}
