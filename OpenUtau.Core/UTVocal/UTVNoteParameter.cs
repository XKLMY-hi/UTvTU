using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.UTVocal;

/// <summary>Immutable definition supplied by a trusted in-process adapter, never by a project or bank.</summary>
public sealed class UTVNoteParameter {
    public string Key { get; }
    public string Name { get; }
    public UExpressionType Type { get; }
    public float Minimum { get; }
    public float Maximum { get; }
    public float DefaultValue { get; }
    public IReadOnlyList<string> Options { get; }

    internal UTVNoteParameter(UExpressionDescriptor descriptor) {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.abbr is not { Length: > 2 } key || !key.StartsWith("uv", StringComparison.Ordinal) ||
                key.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '_') ||
                string.IsNullOrWhiteSpace(descriptor.name) || descriptor.isFlag ||
                descriptor.type is not (UExpressionType.Options or UExpressionType.Numerical) ||
                !float.IsFinite(descriptor.min) || !float.IsFinite(descriptor.max) || descriptor.min > descriptor.max ||
                !float.IsFinite(descriptor.CustomDefaultValue) ||
                descriptor.CustomDefaultValue < descriptor.min || descriptor.CustomDefaultValue > descriptor.max)
            throw new ArgumentException("Invalid UTVocal note parameter.", nameof(descriptor));
        if (descriptor.type == UExpressionType.Options && (descriptor.options is not { Length: > 0 } ||
                descriptor.options.Any(string.IsNullOrWhiteSpace) || descriptor.min != 0 ||
                descriptor.max != descriptor.options.Length - 1 ||
                descriptor.CustomDefaultValue != MathF.Truncate(descriptor.CustomDefaultValue)))
            throw new ArgumentException("Invalid UTVocal option IDs.", nameof(descriptor));
        Key = key;
        Name = descriptor.name;
        Type = descriptor.type;
        Minimum = descriptor.min;
        Maximum = descriptor.max;
        DefaultValue = descriptor.CustomDefaultValue;
        Options = Array.AsReadOnly(descriptor.options?.ToArray() ?? []);
    }

    internal UExpressionDescriptor Bind(UTVSinger bank) => Key == "uvc" ? bank.VoiceSelector :
        Type == UExpressionType.Options
            ? new UExpressionDescriptor(Name, Key, false, Options.ToArray()) { defaultValue = DefaultValue }
            : new UExpressionDescriptor(Name, Key, Minimum, Maximum, DefaultValue);
}

/// <summary>One immutable engine input. Null means "no override", distinct from an explicit zero.
/// A value from another bank can be outside the active range; the engine can inspect Stored
/// and report a missing voice or option instead of silently substituting it.</summary>
public readonly record struct UTVNoteValue(string Key, float? Stored, float DefaultValue) {
    public float Value => Stored ?? DefaultValue;
}
