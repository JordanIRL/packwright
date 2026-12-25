using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Packwright.Core.Packaging;

/// <summary>
/// Signs with a certificate from a personal certificate store, through Windows PowerShell: devices check the signatures
/// with it too. Windows uses the private key itself and asks for a PIN or password when the key needs one, so neither
/// ever passes through Packwright.
/// </summary>
public sealed class WindowsScriptSigner : IScriptSigner
{
    private const string CodeSigning = "1.3.6.1.5.5.7.3.3";

    /// <summary>
    /// Reads the request from standard input, so file names never become part of a command. Signing stops at the first file
    /// that fails. A timestamp service that can't be found leaves a file signed without a timestamp, and Windows calls
    /// that valid, so the timestamp is looked at separately.
    /// </summary>
    internal const string Script = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'

        function Send($Value)
        {
            $json = ConvertTo-Json -InputObject $Value -Depth 4 -Compress
            [System.Console]::Out.Write([System.Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($json)))
        }

        function Read-Signature([System.String]$Path)
        {
            $signature = Get-AuthenticodeSignature -LiteralPath $Path
            @{
                status = $signature.Status.ToString()
                message = [System.String]$signature.StatusMessage
                thumbprint = $(if ($signature.SignerCertificate) { $signature.SignerCertificate.Thumbprint } else { '' })
                hasTimestamp = $null -ne $signature.TimeStamperCertificate
            }
        }

        try
        {
            $request = [System.Console]::In.ReadToEnd() | ConvertFrom-Json
            $signatures = [System.Collections.Generic.List[System.Object]]::new()
            if ($request.thumbprint)
            {
                $certificate = @('CurrentUser', 'LocalMachine') | ForEach-Object { Get-Item -LiteralPath "Cert:\$_\My\$($request.thumbprint)" -ErrorAction Ignore } |
                    Where-Object { $_.HasPrivateKey } | Select-Object -First 1
                if (!$certificate) { throw "The certificate $($request.thumbprint) or its private key can't be found." }
                $parameters = @{ Certificate = $certificate; HashAlgorithm = 'SHA256'; IncludeChain = 'NotRoot' }
                if ($request.timestampServer) { $parameters.TimestampServer = $request.timestampServer }
            }

            foreach ($file in $request.files)
            {
                $said = ''
                if ($request.thumbprint)
                {
                    $result = Set-AuthenticodeSignature -LiteralPath $file @parameters
                    if ($result.Status -ne 'Valid') { $said = [System.String]$result.StatusMessage }
                }

                $signature = Read-Signature $file
                $signature.said = $said
                $signatures.Add($signature)
                if ($request.thumbprint -and ($signature.status -eq 'NotSigned' -or ($request.timestampServer -and !$signature.hasTimestamp))) { break }
            }

            Send @{ signatures = $signatures.ToArray() }
        }
        catch
        {
            Send @{ error = $_.Exception.Message }
        }
        """;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record Request(string? Thumbprint, string? TimestampServer, IReadOnlyList<string> Files);

    private sealed record Signature(string Status, string? Message, string? Thumbprint, bool HasTimestamp, string? Said);

    private sealed record Response(Signature[]? Signatures, string? Error);

    public IReadOnlyList<SigningCertificate> FindCertificates()
    {
        var found = new Dictionary<string, SigningCertificate>(StringComparer.OrdinalIgnoreCase);
        foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            try
            {
                using var store = new X509Store(StoreName.My, location);
                store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                foreach (var certificate in store.Certificates)
                {
                    using (certificate)
                    {
                        // The same certificate can be in both stores, with its key in only one of them.
                        if (SignsCode(certificate) && (!found.TryGetValue(certificate.Thumbprint, out var other) || (certificate.HasPrivateKey && !other.HasPrivateKey)))
                        {
                            found[certificate.Thumbprint] = Describe(certificate);
                        }
                    }
                }
            }
            catch (CryptographicException)
            {
                // A store that can't be opened has nothing to offer. The other one may.
            }
        }

        return [.. found.Values.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ThenByDescending(c => c.ValidTo)];
    }

    internal static bool SignsCode(X509Certificate2 certificate) =>
        certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(e => e.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == CodeSigning));

    internal static SigningCertificate Describe(X509Certificate2 certificate)
    {
        var name = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
        return new(certificate.Thumbprint, string.IsNullOrWhiteSpace(name) ? certificate.Subject : name,
            certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: true), certificate.NotBefore, certificate.NotAfter, certificate.HasPrivateKey);
    }

    public void Sign(IReadOnlyList<string> files, SigningCertificate certificate, string? timestampServer, CancellationToken ct)
    {
        if (files.Count == 0)
        {
            return;
        }

        var signatures = Run(new(certificate.Thumbprint, timestampServer, files), ct);
        if (signatures.Length == 0)
        {
            throw new SigningException("Windows PowerShell didn't sign anything. Build again.");
        }

        // It stops at a file that failed, so only the last one can have.
        var last = signatures[^1];
        var name = Path.GetFileName(files[signatures.Length - 1]);
        if (last.Status == ScriptSignature.NotSigned)
        {
            throw new SigningException($"Windows couldn't sign {name}: {Sentence(last.Said, last.Message)} Check that you can use the certificate's private key.");
        }

        if (timestampServer is not null && !last.HasTimestamp)
        {
            throw ScriptSigning.NoTimestamp(timestampServer);
        }
    }

    public IReadOnlyList<ScriptSignature> Read(IReadOnlyList<string> files, CancellationToken ct) =>
        files.Count == 0 ? [] : [.. Run(new(null, null, files), ct).Select(s => new ScriptSignature(s.Status, s.Message ?? string.Empty, s.Thumbprint ?? string.Empty, s.HasTimestamp))];

    private static string Sentence(params string?[] texts) =>
        (texts.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))?.Trim().TrimEnd('.') ?? "it gave no reason") + ".";

    private static Signature[] Run(Request request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0");
        var start = new ProcessStartInfo(Path.Combine(folder, "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Encoding.ASCII,
            StandardOutputEncoding = Encoding.ASCII,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-InputFormat", "None", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(Script)) })
        {
            start.ArgumentList.Add(argument);
        }

        // PowerShell 7 puts its own modules in this variable, and Windows PowerShell can't load the signing cmdlets from there.
        start.Environment.Remove("PSModulePath");

        try
        {
            using var process = Process.Start(start) ?? throw new SigningException("Couldn't start Windows PowerShell to sign the scripts.");
            using var stop = ct.Register(() => Stop(process));
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                // The serializer escapes everything beyond ASCII, so the console's code page doesn't matter.
                process.StandardInput.Write(JsonSerializer.Serialize(request, Json));
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // It stopped before reading the request. What it wrote says why.
            }

            process.WaitForExit();
            ct.ThrowIfCancellationRequested();
            return Read(output.GetAwaiter().GetResult(), errors.GetAwaiter().GetResult());
        }
        catch (Win32Exception ex)
        {
            throw new SigningException($"Couldn't start Windows PowerShell to sign the scripts: {ex.Message}", ex);
        }
    }

    private static Signature[] Read(string output, string errors)
    {
        Response? response = null;
        try
        {
            response = JsonSerializer.Deserialize<Response>(Convert.FromBase64String(output.Trim()), Json);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
        }

        return response switch
        {
            { Signatures: { } signatures } => signatures,
            { Error: { } error } => throw new SigningException($"Windows couldn't sign or check the scripts: {Sentence(error)}"),
            _ => throw new SigningException($"Windows PowerShell stopped while signing or checking the scripts: {Sentence(errors.Split('\n')[0])}"),
        };
    }

    private static void Stop(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // It finished by itself.
        }
    }
}