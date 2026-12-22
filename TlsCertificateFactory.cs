using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace OcEditor.Server;

/// <summary>
/// TLS 证书的加载与自签证书生成。
/// 安装程序用 --tls-generate 生成 PEM 证书与私钥，服务端启动时按 config.yml 中的 tls-cert/tls-key 加载。
/// </summary>
internal static class TlsCertificateFactory
{
    public const string CertFileName = "server-cert.pem";
    public const string KeyFileName = "server-key.pem";

    /// <summary>生成自签证书与 PKCS#8 私钥，文件名固定，便于安装程序直接引用。</summary>
    public static void Generate(ServerConfig config, Action<string> log)
    {
        var directory = Path.GetFullPath(config.TlsGenerateDir!);
        Directory.CreateDirectory(directory);
        var hosts = CollectHosts(config.TlsGenerateHosts);
        var commonName = hosts.FirstOrDefault(host => !IPAddress.TryParse(host, out _)) ?? Environment.MachineName;

        using var rsa = RSA.Create(3072);
        var request = new CertificateRequest(
            $"CN={commonName}",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        var alternativeNames = new SubjectAlternativeNameBuilder();
        foreach (var host in hosts)
        {
            if (IPAddress.TryParse(host, out var address)) alternativeNames.AddIpAddress(address);
            else alternativeNames.AddDnsName(host);
        }
        request.CertificateExtensions.Add(alternativeNames.Build());

        var notBefore = DateTimeOffset.UtcNow.AddDays(-1);
        var notAfter = DateTimeOffset.UtcNow.AddDays(config.TlsGenerateDays);
        using var certificate = request.CreateSelfSigned(notBefore, notAfter);

        var certPath = Path.Combine(directory, CertFileName);
        var keyPath = Path.Combine(directory, KeyFileName);
        File.WriteAllText(certPath, certificate.ExportCertificatePem());
        File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());

        log($"证书：{certPath}");
        log($"私钥：{keyPath}");
        log($"主机：{string.Join(", ", hosts)}");
        log($"有效期：{notBefore:yyyy-MM-dd} → {notAfter:yyyy-MM-dd}");
        log($"指纹：{certificate.Thumbprint}");
        log($"OCEDITOR_TLSCERT {System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["cert"] = certPath,
            ["key"] = keyPath,
            ["thumbprint"] = certificate.Thumbprint,
            ["notAfter"] = notAfter.ToString("O")
        })}");
    }

    /// <summary>加载启动证书：PFX/P12 使用密码；PEM/CRT 需要配套私钥。</summary>
    public static X509Certificate2 Load(ServerConfig config)
    {
        var certPath = Path.GetFullPath(config.TlsCertPath!);
        var extension = Path.GetExtension(certPath).ToLowerInvariant();
        X509Certificate2 certificate;
        if (extension is ".pfx" or ".p12")
        {
#pragma warning disable SYSLIB0057 // net8 仍使用 X509Certificate2 构造函数加载 PKCS#12
            certificate = new X509Certificate2(
                certPath,
                config.TlsCertPassword,
                X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
#pragma warning restore SYSLIB0057
        }
        else
        {
            var keyPath = Path.GetFullPath(config.TlsKeyPath
                ?? throw new ArgumentException("PEM/CRT 证书需要在 config.yml 中配置 tls-key 指定私钥"));
            var pem = X509Certificate2.CreateFromPemFile(certPath, keyPath);
            // Windows 上临时密钥无法直接被 Kestrel 使用：导出 PFX 再导入一次。
#pragma warning disable SYSLIB0057
            certificate = new X509Certificate2(pem.Export(X509ContentType.Pfx));
#pragma warning restore SYSLIB0057
            pem.Dispose();
        }

        if (!certificate.HasPrivateKey)
        {
            certificate.Dispose();
            throw new ArgumentException("证书不包含私钥，无法用于 TLS 监听");
        }
        return certificate;
    }

    private static IReadOnlyList<string> CollectHosts(string? extra)
    {
        var hosts = new List<string> { "localhost", "127.0.0.1", "::1", Environment.MachineName };
        foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (network.OperationalStatus != OperationalStatus.Up) continue;
            if (network.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var address in network.GetIPProperties().UnicastAddresses)
            {
                var ip = address.Address;
                if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                {
                    hosts.Add(ip.ToString());
                }
            }
        }
        if (!string.IsNullOrWhiteSpace(extra))
        {
            foreach (var part in extra.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                hosts.Add(part);
            }
        }
        return hosts
            .Where(host => !string.IsNullOrWhiteSpace(host))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
