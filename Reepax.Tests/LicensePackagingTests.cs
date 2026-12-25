using System.IO;
using System.IO.Compression;
using System.Xml.Linq;
using SharpCompress.Archives;
using Xunit;

namespace Reepax.Tests;

public sealed class LicensePackagingTests
{
    [Fact]
    public void GermanOverview_TracksOriginalComponentVersionsAndSources()
    {
        var legal = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "legal"));
        var original = File.ReadAllText(Path.Combine(legal, "THIRD_PARTY_LICENSES.md"));
        var german = File.ReadAllText(Path.Combine(legal, "de", "THIRD_PARTY_LICENSES.md"));

        static string[] Versions(string text) => text.Split('\n').Where(line => line.StartsWith('|'))
            .Skip(2).Select(line => line.Split('|')[2].Trim()).ToArray();
        static string[] Links(string text) => System.Text.RegularExpressions.Regex.Matches(text, @"https://[^)]+")
            .Select(match => match.Value).Order().ToArray();

        Assert.NotEmpty(Versions(original));
        Assert.Equal(Versions(original), Versions(german));
        Assert.Equal(Links(original), Links(german));
    }

    [Fact]
    public void BundledDecoder_ShipsTheSameNoticesAsTheApplication()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var project = XDocument.Load(Path.Combine(root, "Reepax", "Reepax.csproj"));
        var decoder = project.Descendants("PackageReference").Single(p => (string?)p.Attribute("Include") == "SharpCompress");
        var version = decoder.Attribute("Version")!.Value.Trim('[', ']');
        using var package = ZipFile.OpenRead(Path.Combine(root, "vendor", "packages", $"SharpCompress.{version}.nupkg"));
        using var manifest = package.GetEntry("SharpCompress.nuspec")!.Open();
        var license = XDocument.Load(manifest).Descendants().Single(e => e.Name.LocalName == "license");
        Assert.Equal("file", (string?)license.Attribute("type"));
        Assert.Equal("SHARPCOMPRESS_NOTICES.txt", license.Value);

        using var reader = new StreamReader(package.GetEntry(license.Value)!.Open());
        var notices = reader.ReadToEnd();
        Assert.Equal(notices, File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "legal", license.Value)),
            ignoreLineEndingDifferences: true);
        Assert.Contains("JCraft,Inc.", notices);
        Assert.Contains("Microsoft Public License", notices);
        Assert.Contains("UnRAR source code may be used", notices);
        Assert.Contains("Claunia.com", notices);
        Assert.Contains("Oleg Stepanischev", notices);

        using var library = package.Entries.Single(e => e.Name == "SharpCompress.dll").Open();
        using var bytes = new MemoryStream();
        library.CopyTo(bytes);
        Assert.Equal(bytes.ToArray(), File.ReadAllBytes(typeof(ArchiveFactory).Assembly.Location));
    }
}
