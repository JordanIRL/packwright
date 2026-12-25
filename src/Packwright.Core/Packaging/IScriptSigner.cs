namespace Packwright.Core.Packaging;

/// <summary>Adds signatures to script files and reads them back. Tests use their own.</summary>
public interface IScriptSigner
{
    /// <summary>The code-signing certificates on this PC, including ones that can't sign at the moment.</summary>
    IReadOnlyList<SigningCertificate> FindCertificates();

    /// <summary>Signs each file in place.</summary>
    /// <exception cref="SigningException">A file couldn't be signed.</exception>
    void Sign(IReadOnlyList<string> files, SigningCertificate certificate, string? timestampServer, CancellationToken ct);

    /// <summary>Reads the signature of each file, in the same order.</summary>
    IReadOnlyList<ScriptSignature> Read(IReadOnlyList<string> files, CancellationToken ct);
}

/// <summary>What Packwright knows about a certificate. The private key stays in Windows.</summary>
public sealed record SigningCertificate(string Thumbprint, string Name, string Issuer, DateTimeOffset ValidFrom, DateTimeOffset ValidTo, bool HasPrivateKey)
{
    /// <summary>Why the certificate can't sign at the moment, or null when it can.</summary>
    public string? Problem(DateTimeOffset now) =>
        !HasPrivateKey ? $"The signing certificate {Name} has no private key on this PC, so it can't sign."
        : now >= ValidTo ? $"The signing certificate {Name} expired on {Day(ValidTo)}."
        : now < ValidFrom ? $"The signing certificate {Name} isn't valid until {Day(ValidFrom)}."
        : null;

    public static string Day(DateTimeOffset date) => date.ToLocalTime().ToString("d MMM yyyy", System.Globalization.CultureInfo.CurrentCulture);
}

/// <summary>A file's signature as Windows PowerShell sees it.</summary>
/// <param name="Status">Valid, NotSigned, HashMismatch and so on.</param>
/// <param name="Message">What Windows says about it.</param>
/// <param name="Thumbprint">The certificate that signed the file. Empty when nobody did.</param>
public sealed record ScriptSignature(string Status, string Message, string Thumbprint, bool HasTimestamp)
{
    public const string Valid = "Valid";
    public const string NotSigned = "NotSigned";
    public const string HashMismatch = "HashMismatch";
}

/// <summary>The scripts couldn't be signed, or a signature isn't right. The message says what to do.</summary>
public sealed class SigningException(string message, Exception? inner = null) : Exception(message, inner);