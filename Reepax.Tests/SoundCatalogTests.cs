using System.IO;
using Reepax.Models;
using Reepax.Services.Audio;
using Xunit;

namespace Reepax.Tests;

[Trait("Category", "Unit")]
public sealed class SoundCatalogTests
{
    [Fact]
    public void Catalog_OnlyOffersRegisteredSoundsInTheMatchingCategory()
    {
        Assert.Equal(new[] { "Crest", "Ping", "Release", "Ripple", "Signal", "Summit", "Tine" },
            SoundCatalog.Completion.Sounds.Select(sound => sound.Text));
        Assert.Equal(new[] { "Downlink", "Nightfall", "Nudge", "Shake", "Shrug", "Stack", "Wrap" },
            SoundCatalog.Failure.Sounds.Select(sound => sound.Text));
        foreach (var catalog in new[] { SoundCatalog.Completion, SoundCatalog.Failure })
        {
            foreach (var ignored in new[] { "etc/toggle.wav", "../custom.mp3", "sounds/31.wav", "sounds/click/nib.wav" })
                Assert.Null(catalog.Resolve(ignored));
            foreach (var option in catalog.Sounds)
            {
                Assert.Equal(option.Value, catalog.SanitizeSelection(option.Text.ToLowerInvariant()));
                Assert.Equal(option.FullPath, catalog.Resolve(option.Value.ToUpperInvariant().Replace('/', '\\')));
            }
        }
    }

    [Fact]
    public void LegacySelections_KeepIndependentVolumesAndRejectCrossCategoryValues()
    {
        var settings = new AppSettings { SelectedCompletionSound = "12.mp3", SelectedErrorSound = "5.mp3",
            CompletionSoundVolume = 25, ErrorSoundVolume = 75, ClickSoundVolume = -1, ToggleSoundVolume = 110, UntoggleSoundVolume = 0 };
        AppSettings.SanitizeSoundSettings(settings);
        Assert.Equal("sounds/completion/crest.wav", settings.SelectedCompletionSound);
        Assert.Equal("sounds/failure/downlink.wav", settings.SelectedErrorSound);
        Assert.Equal(25, settings.CompletionSoundVolume);
        Assert.Equal(75, settings.ErrorSoundVolume);
        Assert.Equal((0, 110, 0), (settings.ClickSoundVolume, settings.ToggleSoundVolume, settings.UntoggleSoundVolume));
        foreach (var sound in SoundCatalog.Completion.Sounds.Concat(SoundCatalog.Failure.Sounds))
        {
            settings.SelectedCompletionSound = settings.SelectedErrorSound = sound.Value;
            AppSettings.SanitizeSoundSettings(settings);
            bool completion = SoundCatalog.Completion.Sounds.Contains(sound);
            Assert.Equal(completion ? sound.Value : SoundCatalog.Completion.DefaultSound, settings.SelectedCompletionSound);
            Assert.Equal(completion ? SoundCatalog.Failure.DefaultSound : sound.Value, settings.SelectedErrorSound);
        }
    }

    [Fact]
    public void BundledWaveFiles_AreNonSilentPcmWithPeakHeadroom()
    {
        var paths = SoundCatalog.Completion.Sounds.Concat(SoundCatalog.Failure.Sounds).Select(s => s.FullPath)
            .Concat(Enum.GetValues<InteractionSound>().Select(SoundCatalog.InteractionPath)).ToArray();
        Assert.Equal(17, paths.Distinct().Count());
        foreach (var path in paths)
        {
            using var input = new BinaryReader(File.OpenRead(path));
            Assert.Equal("RIFF", new string(input.ReadChars(4)));
            input.ReadUInt32();
            Assert.Equal("WAVE", new string(input.ReadChars(4)));
            bool format = false, data = false;
            while (input.BaseStream.Position + 8 <= input.BaseStream.Length)
            {
                string chunk = new(input.ReadChars(4));
                uint size = input.ReadUInt32();
                long end = input.BaseStream.Position + size;
                Assert.True(end <= input.BaseStream.Length);
                if (chunk == "fmt ")
                {
                    Assert.Equal(1, input.ReadUInt16());
                    Assert.Equal(2, input.ReadUInt16());
                    Assert.Equal(48000u, input.ReadUInt32());
                    input.ReadUInt32();
                    input.ReadUInt16();
                    Assert.Equal(16, input.ReadUInt16());
                    format = true;
                }
                if (chunk == "data")
                {
                    Assert.Equal(0u, size % 4);
                    var samples = new short[size / 2];
                    for (int i = 0; i < samples.Length; i++) samples[i] = input.ReadInt16();
                    Assert.InRange(samples.Max(sample => Math.Abs((int)sample)), 1, 23200);
                    double level = LoudestWindow(samples);
                    // Preserve the old reference level at 100%, with real gain above it.
                    double At(int percent) => level + 20 * Math.Log10(AudioNotificationService.ConvertToMediaPlayerVolume(percent));
                    double reference = -22.5 + 20 * Math.Log10(0.99);
                    Assert.True(Math.Abs(At(100) - reference) < 0.1, $"{Path.GetFileName(path)} measured {At(100):F2} dB");
                    Assert.InRange(At(150) - At(100), 3.52, 3.53);
                    Assert.InRange(At(125) - At(100), 1.93, 1.95);
                    data = true;
                }
                input.BaseStream.Position = end + (size & 1);
            }
            Assert.True(format && data);
        }
    }

    // K-weighted energy over the loudest 150 ms, including zero padding for short clicks.
    private static double LoudestWindow(short[] stereo)
    {
        const int window = 7200;
        var energy = new double[stereo.Length / 2 + window];
        for (int channel = 0; channel < 2; channel++)
        {
            double x1 = 0, x2 = 0, y1 = 0, y2 = 0, z1 = 0, z2 = 0;
            for (int i = 0; i < energy.Length; i++)
            {
                double x = i < stereo.Length / 2 ? stereo[2 * i + channel] / 32768.0 : 0;
                double y = 1.53512485958697 * x - 2.69169618940638 * x1 + 1.19839281085285 * x2
                    + 1.69065929318241 * y1 - 0.73248077421585 * y2;
                double z = y - 2 * y1 + y2 + 1.99004745483398 * z1 - 0.99007225036621 * z2;
                energy[i] += z * z;
                (x2, x1, y2, y1, z2, z1) = (x1, x, y1, y, z1, z);
            }
        }
        double sum = 0, highest = 0;
        for (int i = 0; i < energy.Length; i++)
        {
            sum += energy[i] - (i >= window ? energy[i - window] : 0);
            highest = Math.Max(highest, sum);
        }
        return -0.691 + 10 * Math.Log10(highest / window);
    }
}
