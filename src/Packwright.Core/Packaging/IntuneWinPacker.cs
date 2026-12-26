using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace Packwright.Core.Packaging;

/// <summary>Encryption details stored in the Detection.xml of an .intunewin file.</summary>
public sealed record IntuneWinEncryption(byte[] EncryptionKey, byte[] MacKey, byte[] InitializationVector, byte[] Mac, byte[] FileDigest, long UnencryptedContentSize);

/// <summary>
/// Writes and reads .intunewin files: an outer zip holding Detection.xml and the
/// AES-256-CBC encrypted, HMAC-SHA256 signed zip of the package folder.
/// </summary>
public static class IntuneWinPacker
{
    public const string ToolVersion = "1.8.6.0";
    public const string ContentEntry = "IntuneWinPackage/Contents/IntunePackage.intunewin";
    public const string MetadataEntry = "IntuneWinPackage/Metadata/Detection.xml";

    private const int MacLength = 32;
    private const int IvLength = 16;

    /// <summary>Packs <paramref name="sourceFolder"/> into &lt;setup file name&gt;.intunewin in <paramref name="outputFolder"/>.</summary>
    public static async Task<string> CreateAsync(string sourceFolder, string setupFile, string outputFolder, string? name = null, CancellationToken ct = default)
    {
        var setupName = Path.GetFileName(setupFile);
        if (string.IsNullOrWhiteSpace(setupName) || !File.Exists(Path.Combine(sourceFolder, setupName)))
        {
            throw new FileNotFoundException($"The setup file {setupName} isn't in {sourceFolder}.", setupName);
        }

        Directory.CreateDirectory(outputFolder);
        var work = Path.Combine(Path.GetTempPath(), "packwright-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var contentZip = Path.Combine(work, "content.zip");
            // Installers are compressed already, so the strongest compression takes much longer for almost no gain.
            await ZipFile.CreateFromDirectoryAsync(sourceFolder, contentZip, CompressionLevel.Fastest,
                includeBaseDirectory: false, ct).ConfigureAwait(false);

            var encrypted = Path.Combine(work, "IntunePackage.intunewin");
            var encryption = await EncryptAsync(contentZip, encrypted, ct).ConfigureAwait(false);

            var target = Path.Combine(outputFolder, Path.GetFileNameWithoutExtension(setupName) + ".intunewin");
            var tempTarget = Path.Combine(outputFolder, $".packwright-{Guid.NewGuid():N}.tmp");
            try
            {
                await using (var stream = new FileStream(tempTarget, FileMode.CreateNew, FileAccess.Write))
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    var content = archive.CreateEntry(ContentEntry, CompressionLevel.NoCompression);
                    await using (var entryStream = content.Open())
                    await using (var source = File.OpenRead(encrypted))
                    {
                        await source.CopyToAsync(entryStream, ct).ConfigureAwait(false);
                    }

                    var metadata = archive.CreateEntry(MetadataEntry, CompressionLevel.NoCompression);
                    await using (var entryStream = metadata.Open())
                    {
                        await DetectionXml(name ?? setupName, setupName, encryption).SaveAsync(entryStream, SaveOptions.None, ct).ConfigureAwait(false);
                    }
                }

                var existingTarget = new FileInfo(target);
                if (existingTarget.Exists && (existingTarget.Attributes & FileAttributes.ReadOnly) != 0)
                {
                    existingTarget.Attributes &= ~FileAttributes.ReadOnly;
                }

                File.Move(tempTarget, target, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempTarget))
                    {
                        File.Delete(tempTarget);
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }

                throw;
            }

            return target;
        }
        finally
        {
            try
            {
                Directory.Delete(work, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Encrypts <paramref name="input"/> to <paramref name="output"/> as [HMAC][IV][ciphertext].</summary>
    public static async Task<IntuneWinEncryption> EncryptAsync(string input, string output, CancellationToken ct = default)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var macKey = RandomNumberGenerator.GetBytes(32);
        var iv = RandomNumberGenerator.GetBytes(IvLength);

        byte[] digest;
        await using (var source = File.OpenRead(input))
        {
            digest = await SHA256.HashDataAsync(source, ct).ConfigureAwait(false);
        }

        var size = new FileInfo(input).Length;
        byte[] mac;
        await using (var target = new FileStream(output, FileMode.Create, FileAccess.ReadWrite))
        {
            target.Write(new byte[MacLength]);
            target.Write(iv);

            using (var aes = Aes.Create())
            {
                aes.Key = key;
                aes.IV = iv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                using var encryptor = aes.CreateEncryptor();
                await using var crypto = new CryptoStream(target, encryptor, CryptoStreamMode.Write, leaveOpen: true);
                await using (var source = File.OpenRead(input))
                {
                    await source.CopyToAsync(crypto, ct).ConfigureAwait(false);
                }

                await crypto.FlushFinalBlockAsync(ct).ConfigureAwait(false);
            }

            target.Position = MacLength;
            mac = await HMACSHA256.HashDataAsync(macKey, target, ct).ConfigureAwait(false);
            target.Position = 0;
            target.Write(mac);
        }

        return new IntuneWinEncryption(key, macKey, iv, mac, digest, size);
    }

    /// <summary>Reads Detection.xml from an .intunewin file.</summary>
    public static (string Name, string SetupFile, IntuneWinEncryption Encryption) ReadMetadata(string intunewinFile)
    {
        using var archive = ZipFile.OpenRead(intunewinFile);
        var entry = archive.GetEntry(MetadataEntry) ?? throw new InvalidDataException("This file has no Detection.xml.");
        using var stream = entry.Open();
        using var xmlReader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var root = XDocument.Load(xmlReader).Root ?? throw new InvalidDataException("Detection.xml is empty.");
        var info = root.Element("EncryptionInfo") ?? throw new InvalidDataException("Detection.xml has no encryption details.");
        byte[] B64(string element, int expectedLength)
        {
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(((string?)info.Element(element) ?? string.Empty).Trim());
            }
            catch (FormatException ex)
            {
                throw new InvalidDataException($"Detection.xml has invalid base64 in {element}.", ex);
            }

            if (bytes.Length != expectedLength)
            {
                throw new InvalidDataException($"Detection.xml has invalid {element} length.");
            }

            return bytes;
        }

        if (!long.TryParse(((string?)root.Element("UnencryptedContentSize") ?? "0").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var contentSize))
        {
            throw new InvalidDataException("Detection.xml has an invalid UnencryptedContentSize.");
        }

        var encryption = new IntuneWinEncryption(
            B64("EncryptionKey", 32),
            B64("MacKey", 32),
            B64("InitializationVector", IvLength),
            B64("Mac", MacLength),
            B64("FileDigest", 32),
            contentSize);
        return ((string?)root.Element("Name") ?? string.Empty, (string?)root.Element("SetupFile") ?? string.Empty, encryption);
    }

    /// <summary>Checks the signature and digest of an .intunewin file and extracts its package folder.</summary>
    public static async Task ExtractAsync(string intunewinFile, string destinationFolder, CancellationToken ct = default)
    {
        var (_, _, encryption) = ReadMetadata(intunewinFile);
        var work = Path.Combine(Path.GetTempPath(), "packwright-extract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var ciphertextPath = Path.Combine(work, "ciphertext.bin");
            var plainZipPath = Path.Combine(work, "content.zip");
            var storedMac = new byte[MacLength];
            var iv = new byte[IvLength];
            var buffer = new byte[128 * 1024];

            // Pass 1: verify HMAC-SHA256 over [IV][ciphertext] while streaming ciphertext to disk.
            using (var archive = ZipFile.OpenRead(intunewinFile))
            {
                var entry = archive.GetEntry(ContentEntry) ?? throw new InvalidDataException("This file has no package content.");
                await using var entryStream = entry.Open();
                if (!await ReadExactAsync(entryStream, storedMac, ct).ConfigureAwait(false)
                    || !await ReadExactAsync(entryStream, iv, ct).ConfigureAwait(false))
                {
                    throw new InvalidDataException("The package content is incomplete.");
                }

                using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, encryption.MacKey);
                hmac.AppendData(iv);
                await using (var cipherOut = new FileStream(ciphertextPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, useAsync: true))
                {
                    int read;
                    while ((read = await entryStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        hmac.AppendData(buffer, 0, read);
                        await cipherOut.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    }
                }

                var mac = hmac.GetHashAndReset();
                if (!CryptographicOperations.FixedTimeEquals(mac, storedMac) || !CryptographicOperations.FixedTimeEquals(mac, encryption.Mac))
                {
                    throw new CryptographicException("The package signature doesn't match. The file is damaged or was changed.");
                }

                if (!CryptographicOperations.FixedTimeEquals(iv, encryption.InitializationVector))
                {
                    throw new CryptographicException("The package initialisation vector doesn't match its metadata.");
                }
            }

            // Pass 2: stream AES-256-CBC decryption to a temporary zip while verifying length and SHA-256 digest.
            long totalPlain = 0;
            byte[] digest;
            using (var aes = Aes.Create())
            {
                aes.Key = encryption.EncryptionKey;
                aes.IV = iv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                using var decryptor = aes.CreateDecryptor();
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using var cipherIn = new FileStream(ciphertextPath, FileMode.Open, FileAccess.Read, FileShare.Read, buffer.Length, useAsync: true);
                await using var crypto = new CryptoStream(cipherIn, decryptor, CryptoStreamMode.Read);
                await using var plainOut = new FileStream(plainZipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, useAsync: true);
                int read;
                while ((read = await crypto.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    totalPlain += read;
                    sha.AppendData(buffer, 0, read);
                    await plainOut.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }

                digest = sha.GetHashAndReset();
            }

            if (totalPlain != encryption.UnencryptedContentSize || !CryptographicOperations.FixedTimeEquals(digest, encryption.FileDigest))
            {
                throw new CryptographicException("The package content doesn't match its digest.");
            }

            Directory.CreateDirectory(destinationFolder);
            ToolkitLibrary.ExtractArchive(plainZipPath, destinationFolder);
        }
        finally
        {
            try
            {
                if (Directory.Exists(work))
                {
                    Directory.Delete(work, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] destination, CancellationToken ct)
    {
        var offset = 0;
        while (offset < destination.Length)
        {
            var read = await stream.ReadAsync(destination.AsMemory(offset, destination.Length - offset), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    private static XDocument DetectionXml(string name, string setupFile, IntuneWinEncryption encryption)
    {
        XNamespace xsd = "http://www.w3.org/2001/XMLSchema";
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        return new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement("ApplicationInfo",
                new XAttribute(XNamespace.Xmlns + "xsd", xsd),
                new XAttribute(XNamespace.Xmlns + "xsi", xsi),
                new XAttribute("ToolVersion", ToolVersion),
                new XElement("Name", name),
                new XElement("UnencryptedContentSize", encryption.UnencryptedContentSize.ToString(CultureInfo.InvariantCulture)),
                new XElement("FileName", "IntunePackage.intunewin"),
                new XElement("SetupFile", setupFile),
                new XElement("EncryptionInfo",
                    new XElement("EncryptionKey", Convert.ToBase64String(encryption.EncryptionKey)),
                    new XElement("MacKey", Convert.ToBase64String(encryption.MacKey)),
                    new XElement("InitializationVector", Convert.ToBase64String(encryption.InitializationVector)),
                    new XElement("Mac", Convert.ToBase64String(encryption.Mac)),
                    new XElement("ProfileIdentifier", "ProfileVersion1"),
                    new XElement("FileDigest", Convert.ToBase64String(encryption.FileDigest)),
                    new XElement("FileDigestAlgorithm", "SHA256"))));
    }
}
