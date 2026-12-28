using System.IO;

namespace Reepax.Services.Audio;

public sealed record SoundOption(string Value, string Text, string FullPath);

internal enum InteractionSound { Click, Toggle, Untoggle }

public sealed class SoundCatalog
{
    public static SoundCatalog Completion { get; } = new("completion", "Crest", "Ping", "Release", "Ripple", "Signal", "Summit", "Tine");
    public static SoundCatalog Failure { get; } = new("failure", "Downlink", "Nightfall", "Nudge", "Shake", "Shrug", "Stack", "Wrap");

    public IReadOnlyList<SoundOption> Sounds { get; }
    public string DefaultSound => Sounds[0].Value;

    private SoundCatalog(string category, params string[] names)
    {
        Sounds = names.Select(name =>
        {
            string value = $"sounds/{category}/{name.ToLowerInvariant()}.wav";
            return new SoundOption(value, name, Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Assets", value)));
        }).ToArray();
    }

    internal static string InteractionPath(InteractionSound sound) =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Assets", "sounds", sound switch
        {
            InteractionSound.Click => "click/nib.wav",
            InteractionSound.Toggle => "toggle-untoggle/toggle-Clasp.wav",
            InteractionSound.Untoggle => "toggle-untoggle/untoggle-Unclasp.wav",
            _ => throw new ArgumentOutOfRangeException(nameof(sound))
        }));

    private SoundOption? Find(string? value)
    {
        string? normalized = value?.Trim().Replace('\\', '/');
        return Sounds.FirstOrDefault(sound => string.Equals(sound.Value, normalized, StringComparison.OrdinalIgnoreCase));
    }

    internal string? Resolve(string? value) => Find(value)?.FullPath;

    // Old numbered files have no equivalent in the new category-specific sets.
    internal SoundOption Selection(string? value) => Find(value) ?? Sounds.FirstOrDefault(sound =>
        string.Equals(sound.Text, value?.Trim(), StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Path.GetFileName(sound.Value), value?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Sounds[0];

    public string SanitizeSelection(string? value) => Selection(value).Value;
}
