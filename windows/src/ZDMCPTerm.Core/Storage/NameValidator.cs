using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.Storage;

/// <summary>The outcome of <see cref="NameValidator.Validate"/>: the cleaned name, or why it was refused.</summary>
public readonly record struct NameValidation(string? Name, NameValidationError? Error)
{
    public bool IsValid => Error is null;
}

/// <summary>Terminal names: trimmed, 1–64 characters, no <c>/</c> or control characters, unique ignoring case.</summary>
public static class NameValidator
{
    public const int MaxLength = 64;

    public static string Normalize(string raw) => SwiftText.Trim(raw);

    public static NameValidation Validate(string rawName, IEnumerable<TerminalProfile> existingProfiles, Guid? excludingId = null)
    {
        var name = Normalize(rawName);
        if (name.Length == 0) return new(null, new NameValidationError.Empty());
        if (SwiftText.Count(name) > MaxLength) return new(null, new NameValidationError.TooLong(MaxLength));
        if (name.Contains('/') || SwiftText.ContainsControl(name)) return new(null, new NameValidationError.InvalidCharacters());
        var lowered = SwiftText.Lower(name);
        var conflict = existingProfiles.FirstOrDefault(profile =>
            profile.Id != excludingId && SwiftText.Lower(profile.UniqueName) == lowered);
        return conflict is not null
            ? new(null, new NameValidationError.Duplicate(conflict.UniqueName))
            : new(name, null);
    }

    /// <summary><paramref name="baseName"/> cleaned up, with <c>-2</c>, <c>-3</c>… added until no profile has it.</summary>
    public static string SuggestUniqueName(string baseName, IEnumerable<TerminalProfile> existingProfiles)
    {
        var sanitized = string.Concat(SwiftText.Characters(Normalize(baseName).Replace("/", "-", StringComparison.Ordinal))
            .Where(character => !character.EnumerateRunes().All(SwiftText.IsControl)));
        var root = sanitized.Length == 0 ? "terminal" : SwiftText.Prefix(sanitized, MaxLength - 5);
        var existing = existingProfiles.Select(profile => SwiftText.Lower(profile.UniqueName)).ToHashSet(StringComparer.Ordinal);

        if (!existing.Contains(SwiftText.Lower(root))) return root;
        var suffix = 2;
        while (existing.Contains(SwiftText.Lower($"{root}-{suffix}"))) suffix++;
        return $"{root}-{suffix}";
    }
}
