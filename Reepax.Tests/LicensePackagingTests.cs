using System.IO;
using System.IO.Compression;
using System.Xml.Linq;
using SharpCompress.Archives;
using Xunit;

namespace Reepax.Tests;

public sealed class LicensePackagingTests
{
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
