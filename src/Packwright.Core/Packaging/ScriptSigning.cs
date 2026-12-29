using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core.Packaging;

/// <summary>Signs a set of files, then checks that each has the right signature and that nothing else in it changed.</summary>
public static partial class ScriptSigning
{
    private const string BlockStart = "# SIG # Begin signature block";

    /// <summary>The start of the block in a .ps1xml file, where comments look different.</summary>
    private const string XmlBlockStart = "<!-- SIG # Begin signature block -->";

    /// <summary>Windows can't sign a file with fewer characters than this.</summary>
    private const int ShortestFile = 4;

    /// <summary>What Windows adds to a script: one block of comments at the very end.</summary>
    [GeneratedRegex(@"\A(\r\n?|\n){0,2}(?:# SIG # Begin signature block(\r\n?|\n)(# [A-Za-z0-9+/=]+(\r\n?|\n))+# SIG # End signature block|<!-- SIG # Begin signature block -->(\r\n?|\n)(<!-- [A-Za-z0-9+/=]+ -->(\r\n?|\n))+<!-- SIG # End signature block -->)\s*\z")]
    private static partial Regex SignatureBlock();

    /// <summary>
    /// The start of a signature block anywhere in a script, also inside a step, which the script indents. Windows accepts
    /// the signature of such a file, but PowerShell then refuses to run it, because code follows a signature block.
    /// </summary>
    [GeneratedRegex(@"^[ \t]*(?:#|<!--) SIG # Begin signature block", RegexOptions.Multiline)]
    private static partial Regex StrayBlock();

    /// <summary>True when the text has a signature block, valid or not.</summary>
    public static bool HasSignature(string text) => BlockIndex(text) >= 0;

    /// <summary>The text without the signature block at its end.</summary>
    public static string WithoutSignature(string text)
    {
        var start = BlockIndex(text);
        if (start < 0)
        {
            return text;
        }

        // The line break before the block belongs to it.
        if (start > 0 && text[start - 1] is '\n' or '\r')
        {
            start -= start > 1 && text[start - 1] == '\n' && text[start - 2] == '\r' ? 2 : 1;
        }

        return SignatureBlock().IsMatch(text[start..]) ? text[..start] : text;
    }

    private static int BlockIndex(string text) => BlockIndex(text, BlockStart) is >= 0 and var index ? index : BlockIndex(text, XmlBlockStart);

    private static int BlockIndex(string text, string start)
    {
        for (var from = 0; from < text.Length;)
        {
            var found = text.IndexOf(start, from, StringComparison.Ordinal);
            if (found <= 0 || text[found - 1] is '\n' or '\r' or '\uFEFF')
            {
                return found;
            }

            from = found + 1;
        }

        return -1;
    }

    /// <summary>
    /// Identifies the certificate that signed a script, going by its signature block alone. Signing the same script again
    /// gives another signature every time, but the same answer here. Empty for a script without a signature.
    /// </summary>
    internal static string SignerId(string text)
    {
        var bare = WithoutSignature(text);
        if (bare.Length == text.Length)
        {
            return string.Empty;
        }

        var block = text[bare.Length..];
        try
        {
            var isXml = block.TrimStart().StartsWith("<!--", StringComparison.Ordinal);
            var base64 = isXml
                ? string.Concat(block.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .Where(l => !l.StartsWith("<!-- SIG #", StringComparison.Ordinal))
                    .Select(l => l.StartsWith("<!-- ", StringComparison.Ordinal) && l.EndsWith(" -->", StringComparison.Ordinal) ? l[5..^4] : l))
                : string.Concat(block.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .Where(l => !l.StartsWith("# SIG #", StringComparison.Ordinal))
                    .Select(l => l[2..]));
            var content = new AsnReader(Convert.FromBase64String(base64), AsnEncodingRules.BER).ReadSequence();
            content.ReadObjectIdentifier();
            var data = content.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0)).ReadSequence();
            data.ReadInteger();
            data.ReadSetOf();
            data.ReadSequence();
            while (data.PeekTag().TagClass == TagClass.ContextSpecific)
            {
                data.ReadEncodedValue();
            }

            // The issuer and serial number of the certificate.
            var signer = data.ReadSetOf().ReadSequence();
            signer.ReadInteger();
            return Convert.ToHexString(signer.ReadEncodedValue().Span);
        }
        catch (Exception ex) when (ex is AsnContentException or FormatException or ArgumentException)
        {
            return block;
        }
    }

    /// <summary>Why the signing choices can't be used, or null when they can.</summary>
    /// <param name="signer">Looks the certificate up. Null when there's none to ask, for example without a PC to build on.</param>
    public static string? Problem(SigningSettings settings, IScriptSigner? signer, DateTimeOffset now)
    {
        if (!string.IsNullOrWhiteSpace(settings.TimestampServer) && !SigningSettings.IsTimestampServer(settings.TimestampServer))
        {
            return "The timestamp service must be a full address that starts with http://. Windows PowerShell doesn't accept https:// here.";
        }

        if (settings.Thumbprint.Length == 0)
        {
            return "Choose the certificate that signs the scripts, or turn signing off.";
        }

        if (signer is null)
        {
            return null;
        }

        return Find(signer, settings.Thumbprint) is { } certificate
            ? certificate.Problem(now) is { } problem ? problem + " Choose another certificate, or turn signing off." : null
            : $"The certificate this package is signed with isn't on this PC (thumbprint {settings.Thumbprint}). Add it to your personal certificates, choose another or turn signing off.";
    }

    /// <summary>The chosen certificate, ready to sign.</summary>
    /// <exception cref="SigningException">The certificate is missing, expired or has no private key, or the timestamp service isn't valid.</exception>
    public static SigningCertificate FindCertificate(SigningSettings settings, IScriptSigner signer) =>
        Problem(settings, signer, DateTimeOffset.Now) is { } problem
            ? throw new SigningException(problem)
            : Find(signer, settings.Thumbprint)!;

    private static SigningCertificate? Find(IScriptSigner signer, string thumbprint) =>
        signer.FindCertificates().FirstOrDefault(c => string.Equals(c.Thumbprint, thumbprint, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Signs <paramref name="files"/> in <paramref name="root"/> and checks the result. Each file keeps its encoding and
    /// every byte it had: only the signature is added.
    /// </summary>
    /// <exception cref="SigningException">A file couldn't be signed, or its signature isn't right.</exception>
    public static SignedFiles Sign(string root, IReadOnlyList<SigningFile> files, SigningCertificate certificate, SigningSettings settings, IScriptSigner signer, CancellationToken ct = default)
    {
        var timestampServer = settings.TimestampServer.Trim() is { Length: > 0 } server ? server : null;
        var paths = files.Select(f => Path.Combine(root, f.Path)).ToList();
        var originals = new List<byte[]>();
        foreach (var (file, path) in files.Zip(paths))
        {
            ct.ThrowIfCancellationRequested();
            originals.Add(Prepare(file, path));
        }

        signer.Sign(paths, certificate, timestampServer, ct);

        var signed = new SignedFiles();
        for (var i = 0; i < files.Count; i++)
        {
            var content = File.ReadAllBytes(paths[i]);
            CheckContent(files[i], originals[i], content);
            signed.Add(files[i], paths[i], content);
        }

        var signatures = signer.Read(paths, ct);
        if (signatures.Count != files.Count)
        {
            throw new SigningException("Windows PowerShell didn't check every signature. Build again.");
        }

        foreach (var (file, signature) in files.Zip(signatures))
        {
            CheckSignature(file, signature, certificate, timestampServer);
        }

        // Reading the signatures takes a moment. What was checked has to be what goes into the package.
        signed.EnsureUnchanged();
        return signed;
    }

    /// <summary>Reads the file as it should stay. An earlier signature goes, as Windows replaces it too.</summary>
    private static byte[] Prepare(SigningFile file, string path)
    {
        var content = File.ReadAllBytes(path);
        var hasUtf8Bom = content.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        var encoding = EncodingOf(content);
        var text = encoding.GetString(content);
        var bare = WithoutSignature(text);
        if (StrayBlock().IsMatch(bare))
        {
            throw new SigningException($"{file.Path} already has a signature block with more text after it, so it can't be signed. Remove the lines from \"{BlockStart}\" to \"# SIG # End signature block\" in the step or script they came from.");
        }

        if (bare.Length > 0 && bare[^1] is not ('\n' or '\r'))
        {
            // Set-AuthenticodeSignature separates the signature block with a blank line, and Windows SIP can
            // truncate LF-only files that don't end in a line break.
            bare += "\r\n";
        }

        if (bare.Length < ShortestFile)
        {
            // An extension can have an empty module file. Line breaks don't change what it does.
            bare += "\r\n\r\n";
        }

        // Windows PowerShell can't sign big-endian UTF-16, and hashes BOM-less UTF-8 containing non-ASCII bytes
        // using the local ANSI code page unless a UTF-8 BOM is present.
        var needsUtf8Bom = !file.HasIntuneLimit
            && !hasUtf8Bom
            && encoding.CodePage == Encoding.UTF8.CodePage
            && content.AsSpan().IndexOfAnyInRange((byte)0x80, (byte)0xFF) >= 0;
        if (encoding.CodePage == Encoding.BigEndianUnicode.CodePage)
        {
            encoding = new UTF8Encoding(false);
        }
        else if (needsUtf8Bom)
        {
            if (!bare.StartsWith('\uFEFF'))
            {
                bare = "\uFEFF" + bare;
            }
        }
        else if (bare == text)
        {
            return content;
        }

        content = encoding.GetBytes(bare);
        File.WriteAllBytes(path, content);
        return content;
    }

    /// <summary>
    /// UTF-16 for a file that starts with its byte order mark, as New-ModuleManifest in Windows PowerShell writes, UTF-8
    /// when the bytes are valid UTF-8, and Latin-1 otherwise so single-byte ANSI scripts keep every byte unchanged.
    /// </summary>
    internal static Encoding EncodingOf(ReadOnlySpan<byte> content) => content switch
    {
        [0xFF, 0xFE, ..] => new UnicodeEncoding(bigEndian: false, byteOrderMark: false),
        [0xFE, 0xFF, ..] => new UnicodeEncoding(bigEndian: true, byteOrderMark: false),
        _ => Utf8.IsValid(content) ? new UTF8Encoding(false) : Encoding.Latin1,
    };

    private static void CheckContent(SigningFile file, byte[] original, byte[] signed)
    {
        if (!signed.AsSpan().StartsWith(original))
        {
            throw new SigningException($"{file.Path} changed while it was being signed. Build again.");
        }

        if (signed.Length == original.Length)
        {
            throw new SigningException($"{file.Path} wasn't signed. Check that you can use the certificate's private key.");
        }

        if (!SignatureBlock().IsMatch(EncodingOf(original).GetString(signed, original.Length, signed.Length - original.Length)))
        {
            throw new SigningException($"Signing added something other than a signature to {file.Path}, so it wasn't used.");
        }

        if (file.HasIntuneLimit && signed.Length > RemovalRemediation.MaxScriptBytes)
        {
            throw new SigningException($"{file.Path} is {signed.Length / 1024.0:0.0} KB with its signature, which exceeds Intune's 200 KB script size limit. Reduce cleanup items, or don't sign this script.");
        }
    }

    private static void CheckSignature(SigningFile file, ScriptSignature signature, SigningCertificate certificate, string? timestampServer)
    {
        if (signature.Status == ScriptSignature.HashMismatch)
        {
            throw new SigningException($"{file.Path} changed after it was signed, so its signature doesn't match. Build again.");
        }

        if (signature.Status == ScriptSignature.NotSigned)
        {
            throw new SigningException($"{file.Path} wasn't signed. Check that you can use the certificate's private key.");
        }

        if (signature.Status != ScriptSignature.Valid)
        {
            throw new SigningException($"Windows doesn't accept the signature on {file.Path}: {signature.Message.Trim().TrimEnd('.')}. Check that this PC trusts the authority that issued the certificate.");
        }

        if (!string.Equals(signature.Thumbprint, certificate.Thumbprint, StringComparison.OrdinalIgnoreCase))
        {
            throw new SigningException($"{file.Path} was signed with another certificate than the one you chose.");
        }

        if (timestampServer is not null && !signature.HasTimestamp)
        {
            throw NoTimestamp(timestampServer);
        }
    }

    internal static SigningException NoTimestamp(string server) =>
        new($"Couldn't get a timestamp from {server}. Check the address and your connection, or clear the timestamp service to sign without one.");
}

/// <summary>Files that were signed and checked, with what they held at that moment.</summary>
public sealed class SignedFiles
{
    private readonly List<(SigningFile File, string Path, byte[] Hash)> _files = [];

    public IReadOnlyList<SigningFile> Files => _files.Select(f => f.File).ToList();

    internal void Add(SigningFile file, string path, byte[] content) => _files.Add((file, path, SHA256.HashData(content)));

    /// <exception cref="SigningException">A file isn't what was signed any more.</exception>
    public void EnsureUnchanged()
    {
        foreach (var (file, path, hash) in _files)
        {
            byte[]? current = null;
            try
            {
                using var stream = File.OpenRead(path);
                current = SHA256.HashData(stream);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
            }

            if (current is null || !current.AsSpan().SequenceEqual(hash))
            {
                throw new SigningException($"{file.Path} changed after it was signed. Build again.");
            }
        }
    }
}