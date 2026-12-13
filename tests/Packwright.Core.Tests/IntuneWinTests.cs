using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml.Linq;
using Packwright.Core.Packaging;

namespace Packwright.Core.Tests;

public class IntuneWinTests
{
    [Fact]
    public async Task PackedFolderRoundTrips()
    {
        var source = TestPaths.NewTempDirectory();
        File.WriteAllBytes(Path.Combine(source, "Invoke-AppDeployToolkit.exe"), [0x4D, 0x5A, 0x90]);
        Directory.CreateDirectory(Path.Combine(source, "Files"));
        File.Copy(TestPaths.Msi, Path.Combine(source, "Files", Path.GetFileName(TestPaths.Msi)));
        var output = TestPaths.NewTempDirectory();

        var file = await IntuneWinPacker.CreateAsync(source, "Invoke-AppDeployToolkit.exe", output, "Contoso Agent 2.4.1");

        Assert.Equal(Path.Combine(output, "Invoke-AppDeployToolkit.intunewin"), file);
        using (var archive = ZipFile.OpenRead(file))
        {
            Assert.Equal(
                [IntuneWinPacker.ContentEntry, IntuneWinPacker.MetadataEntry],
                archive.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal).ToArray());
        }

        var (name, setup, encryption) = IntuneWinPacker.ReadMetadata(file);
        Assert.Equal("Contoso Agent 2.4.1", name);
        Assert.Equal("Invoke-AppDeployToolkit.exe", setup);
        Assert.Equal(32, encryption.EncryptionKey.Length);
        Assert.Equal(32, encryption.MacKey.Length);
        Assert.Equal(16, encryption.InitializationVector.Length);

        var extracted = TestPaths.NewTempDirectory();
        await IntuneWinPacker.ExtractAsync(file, extracted);
        Assert.Equal(File.ReadAllBytes(TestPaths.Msi), File.ReadAllBytes(Path.Combine(extracted, "Files", Path.GetFileName(TestPaths.Msi))));
        Assert.True(File.Exists(Path.Combine(extracted, "Invoke-AppDeployToolkit.exe")));
    }

    [Fact]
    public async Task DetectionXmlHasTheExpectedShape()
    {
        var source = TestPaths.NewTempDirectory();
        File.WriteAllText(Path.Combine(source, "setup.exe"), "x");
        var file = await IntuneWinPacker.CreateAsync(source, "setup.exe", TestPaths.NewTempDirectory());

        using var archive = ZipFile.OpenRead(file);
        using var stream = archive.GetEntry(IntuneWinPacker.MetadataEntry)!.Open();
        var root = XDocument.Load(stream).Root!;
        Assert.Equal("ApplicationInfo", root.Name.LocalName);
        Assert.Equal("IntunePackage.intunewin", (string?)root.Element("FileName"));
        Assert.Equal("setup.exe", (string?)root.Element("Name"));
        Assert.Equal("ProfileVersion1", (string?)root.Element("EncryptionInfo")!.Element("ProfileIdentifier"));
        Assert.Equal("SHA256", (string?)root.Element("EncryptionInfo")!.Element("FileDigestAlgorithm"));
    }

    [Fact]
    public async Task ChangedContentFailsTheSignatureCheck()
    {
        var source = TestPaths.NewTempDirectory();
        File.WriteAllText(Path.Combine(source, "setup.exe"), "x");
        var file = await IntuneWinPacker.CreateAsync(source, "setup.exe", TestPaths.NewTempDirectory());

        using (var archive = ZipFile.Open(file, ZipArchiveMode.Update))
        {
            var entry = archive.GetEntry(IntuneWinPacker.ContentEntry)!;
            byte[] bytes;
            using (var read = entry.Open())
            using (var ms = new MemoryStream())
            {
                read.CopyTo(ms);
                bytes = ms.ToArray();
            }

            bytes[^1] ^= 0xFF;
            entry.Delete();
            using var write = archive.CreateEntry(IntuneWinPacker.ContentEntry, CompressionLevel.NoCompression).Open();
            write.Write(bytes);
        }

        await Assert.ThrowsAsync<CryptographicException>(() => IntuneWinPacker.ExtractAsync(file, TestPaths.NewTempDirectory()));
    }

    [Fact]
    public async Task MissingSetupFileIsReported()
    {
        var source = TestPaths.NewTempDirectory();
        await Assert.ThrowsAsync<FileNotFoundException>(() => IntuneWinPacker.CreateAsync(source, "setup.exe", TestPaths.NewTempDirectory()));
    }
}
