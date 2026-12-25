using System.Security.Cryptography;
using System.Text;
using Packwright.Core.Packaging;

namespace Packwright.Core.Tests;

/// <summary>Signs the way Windows does, by adding a block of comments, without a certificate or Windows PowerShell.</summary>
internal sealed class FakeSigner : IScriptSigner
{
    private readonly Dictionary<string, (string Hash, string Thumbprint, bool Timestamp)> _signed = new(StringComparer.OrdinalIgnoreCase);

    public static SigningCertificate Contoso { get; } = Certificate("Contoso Code Signing", 'A');

    public List<SigningCertificate> Certificates { get; } = [Contoso];

    /// <summary>Every file that was signed, by name.</summary>
    public List<string> Signed { get; } = [];

    public string? TimestampServer { get; private set; }

    /// <summary>False when the timestamp service can't be reached. Windows then leaves the file signed without a timestamp.</summary>
    public bool TimestampsWork { get; set; } = true;

    /// <summary>Does something to a file after it was signed and before its signature is checked.</summary>
    public Action<string> AfterSigning { get; set; } = _ => { };

    /// <summary>Changes what the check of a file says.</summary>
    public Func<string, ScriptSignature, ScriptSignature> Reading { get; set; } = (_, signature) => signature;

    public Action BeforeSigning { get; set; } = () => { };

    public static SigningCertificate Certificate(string name, char digit, int fromDays = -30, int toDays = 300, bool hasKey = true) =>
        new(new string(digit, 40), name, "Contoso Issuing CA", DateTimeOffset.Now.AddDays(fromDays), DateTimeOffset.Now.AddDays(toDays), hasKey);

    public IReadOnlyList<SigningCertificate> FindCertificates() => Certificates;

    public void Sign(IReadOnlyList<string> files, SigningCertificate certificate, string? timestampServer, CancellationToken ct)
    {
        BeforeSigning();
        ct.ThrowIfCancellationRequested();
        TimestampServer = timestampServer;
        foreach (var file in files)
        {
            File.AppendAllText(file, $"\r\n# SIG # Begin signature block\r\n# {Convert.ToBase64String(RandomNumberGenerator.GetBytes(48))}\r\n# SIG # End signature block\r\n", new UTF8Encoding(false));
            _signed[file] = (Hash(file), certificate.Thumbprint, timestampServer is not null && TimestampsWork);
            Signed.Add(Path.GetFileName(file));
            AfterSigning(file);
        }
    }

    public IReadOnlyList<ScriptSignature> Read(IReadOnlyList<string> files, CancellationToken ct) => files.Select(file =>
    {
        var signature = !ScriptSigning.HasSignature(File.ReadAllText(file)) || !_signed.TryGetValue(file, out var known)
            ? new ScriptSignature(ScriptSignature.NotSigned, "The file is not digitally signed.", string.Empty, false)
            : new ScriptSignature(known.Hash == Hash(file) ? ScriptSignature.Valid : ScriptSignature.HashMismatch, "Signature verified.", known.Thumbprint, known.Timestamp);
        return Reading(file, signature);
    }).ToList();

    private static string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
}