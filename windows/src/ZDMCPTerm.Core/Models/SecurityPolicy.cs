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

    /// <summary>
    /// The built-in POSIX patterns Smart mode asks about: the macOS list, with two fixes. macOS only finds
    /// <c>sudo</c>/<c>su</c>/<c>doas</c> at the very start or after <c>;</c>, <c>&amp;</c>, <c>|</c>, so it misses
    /// <c>"ls\nsudo x"</c> and <c>"  sudo x"</c>; here a line break and leading blanks count too. And macOS wants a
    /// lower-case <c>r</c> next to the <c>f</c>, so it misses <c>rm -Rf</c> and <c>rm -fR</c>; here <c>R</c> counts too.
    /// </summary>
    public static readonly IReadOnlyList<(string Name, string Pattern)> DefaultDangerousPatterns =
    [
        ("Recursive Force Delete", @"\brm\s+[^\n]*-[a-zA-Z]*[rR][a-zA-Z]*f|\brm\s+[^\n]*-[a-zA-Z]*f[a-zA-Z]*[rR]"),
        ("Privilege Escalation (sudo/su)", @"(?:^|[;&|\r\n])\s*(sudo|su|doas)\b"),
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

    /// <summary>
    /// Patterns for PowerShell and cmd, checked as well as <see cref="DefaultDangerousPatterns"/> for every terminal
    /// (a local profile can run WSL bash, an SSH host can be Windows). Both shells ignore case and accept
    /// abbreviated parameters, so every pattern is <c>(?i)</c> and takes prefixes such as <c>-r</c>/<c>-rec</c> for
    /// <c>-Recurse</c>. A command the POSIX list already flags is left to it (lower-case <c>shutdown</c> and
    /// <c>sudo</c> in a POSIX position, <c>rm -rf</c>), so one command does not list the same risk twice.
    /// A pattern looks to the end of the line, not to the next <c>;</c>, <c>|</c> or <c>&amp;</c>, because a quoted
    /// argument can hold them (<c>Remove-Item "C:\R&amp;D" -Recurse</c>); a flag in a later statement can then
    /// trigger it, which only asks.
    /// These are heuristics like the POSIX list: an alias or a built string gets past them, and Strict mode is the
    /// setting that asks for everything.
    /// </summary>
    public static readonly IReadOnlyList<(string Name, string Pattern)> WindowsDangerousPatterns =
    [
        ("Recursive Delete (PowerShell)",
            @"(?i)(?<!\bgit\s+)(?<![\w-])(remove-item|ri|rm|rmdir|rd|del|erase)\b[^\r\n]*(?<![\w-])(?:[-\u2013\u2014]r(?:e(?:c(?:u(?:r(?:s(?:e)?)?)?)?)?)?|--recursive)\b"),
        ("Recursive Delete (cmd)",
            @"(?i)(?<![\w-])(rd|rmdir|del|erase)\b[^\r\n]*?(?<=[\s""'(]|/[a-z?]|\b(?:rd|rmdir|del|erase))/s\b"),
        ("Bulk Delete via Pipeline",
            @"(?i)\b(get-childitem|gci|ls|dir)\b[^\r\n]*\|(?:[^\r\n]*?\b(remove-item|ri)\b|\s*(rm|del|erase)\b)"),
        ("Disk Format / Partition",
            @"(?i)\b(format-volume|clear-disk|initialize-disk|remove-partition|diskpart)\b|(?<![\w-])format(?:\.com)?\s+[a-z]:|\\\\[.?]\\physicaldrive\d"),
        ("Disk Wipe",
            @"(?i)\bcipher(?:\.exe)?\b[^\r\n]*(?<![\w-])/w\b|\bsdelete(?:64)?\b"),
        ("Boot Config / Shadow Copy / Backup Deletion",
            @"(?i)\b(bcdedit|bootrec|bcdboot)\b|\bvssadmin\b[^\r\n]*\b(delete|resize)\b|\bwbadmin\b[^\r\n]*\bdelete\b|\bshadowcopy\b[^\r\n]*\bdelete\b|\bwin32_shadowcopy\b"),
        ("System Power Control (Windows)",
            @"(?i)\b(stop-computer|restart-computer)\b|\b(?-i:(?!shutdown\b))shutdown\b"),
        ("Privilege Escalation (Windows)",
            @"(?i)\b(runas|gsudo)\b|\b(?:(?-i:(?!sudo\b))|(?<!(?:^|[;&|\r\n])\s*))sudo\b"),
        ("Shell Eval (PowerShell)",
            @"(?i)\b(invoke-expression|iex)\b|\[scriptblock\]::create\b|\.invokescript\s*\("),
        ("Download and Run (Windows)",
            @"(?i)\b(iwr|irm|invoke-webrequest|invoke-restmethod|curl|wget|start-bitstransfer)\b[^\r\n]*\|\s*(pwsh|powershell|cmd)\b|\.download(string|file|data)\s*\(|\bcertutil\b[^\r\n]*(?<![\w-])[-/]urlcache\b|\bbitsadmin\b[^\r\n]*(?<![\w-])/transfer\b|\bmsiexec\b[^\r\n]*\bhttps?://"),
        ("Encoded or Policy-Bypass PowerShell",
            @"(?i)\b(powershell|pwsh)(?:\.exe)?\b[^\r\n]*(?<![\w-])[-/](ec|e(?:n(?:c(?:o(?:d(?:e(?:d(?:c(?:o(?:m(?:m(?:a(?:n(?:d)?)?)?)?)?)?)?)?)?)?)?)?)?)\b|\bset-executionpolicy\b|(?<![\w-])[-/](ep|ex[a-z]*)\s+['""]?(bypass|unrestricted)\b"),
        ("Registry Delete / Import",
            @"(?i)\breg(?:\.exe)?\s+(delete|import|restore|unload)\b|\bremove-itemproperty\b|(?<![\w-])(remove-item|ri|rm|del)\b[^\r\n]*\b(hklm|hkcu|hku|hkcr|hkcc):"),
        ("Account / Permission Change",
            @"(?i)\bnet1?(?:\.exe)?\s+(user|localgroup|group)\b[^\r\n]*(?<![\w-])/(add|delete|active:yes)\b|\b(new-localuser|remove-localuser|set-localuser|enable-localuser|add-localgroupmember)\b|\btakeown\b[^\r\n]*(?<![\w-])/r\b|\bicacls\b[^\r\n]*(?<![\w-])/(grant|setowner)\b"),
        ("Force Kill Processes (Windows)",
            @"(?i)\btaskkill\b[^\r\n]*(?<![\w-])/f\b|\b(stop-process|spps)\b[^\r\n]*(?<![\w-])[-\u2013\u2014]f(?:o(?:r(?:c(?:e)?)?)?)?\b|\|\s*(stop-process|spps|kill)\b"),
        ("Windows Persistence (Tasks / Services / Run Keys)",
            @"(?i)\bschtasks\b[^\r\n]*(?<![\w-])/(create|change)\b|\b(register-scheduledtask|new-service|set-service)\b|\bsc(?:\.exe)?\s+(create|config|delete|failure)\b|\\currentversion\\(run|runonce)\b|\\start menu\\programs\\startup\b|\bshell:startup\b"),
        ("Defender / Firewall / Event Log Tampering",
            @"(?i)\b(set|add|remove)-mppreference\b|\bnetsh\b[^\r\n]*firewall\b[^\r\n]*\b(off|disable|delete)\b|\b(set-netfirewallprofile|disable-netfirewallrule|remove-netfirewallrule)\b|\bwevtutil(?:\.exe)?\s+(cl|clear-log|sl|set-log)\b|\b(clear-eventlog|remove-eventlog|limit-eventlog)\b|\bauditpol\b[^\r\n]*(?<![\w-])/(clear|remove|set)\b"),
        ("Script Host / LOLBin Execution",
            @"(?i)\b(mshta|rundll32|regsvr32|wscript|cscript|installutil|regasm|regsvcs|cmstp)(?:\.exe)?\b|\bwmic\b[^\r\n]*\bprocess\b[^\r\n]*\bcall\b"),
        ("Interpreter One-Liner (Windows)",
            @"(?i)\b(pyw?|python[0-9.]*\.exe|node\.exe|perl\.exe|ruby\.exe)\s+-[ce]\b"),
    ];
}
