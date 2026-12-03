using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

public class RsaSignatureOrderTests
{
    [Fact]
    public void RSAではSHA2を先に提示し元の署名器を使う()
    {
        using var rsa = RSA.Create(2048);
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes(rsa.ExportRSAPrivateKeyPem()));
        using var key = new PrivateKeyFile(stream);
        var algorithms = new RsaSha2FirstKeySource(key).HostKeyAlgorithms;

        Assert.Equal(new[] { "rsa-sha2-512", "rsa-sha2-256", "ssh-rsa" }, algorithms.Select(a => a.Name));
        Assert.All(algorithms, a => Assert.Same(key.HostKeyAlgorithms.Single(k => k.Name == a.Name), a));
    }

    [Fact]
    public void ECDSAでは元の署名器と順序を保つ()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes(ecdsa.ExportECPrivateKeyPem()));
        using var key = new PrivateKeyFile(stream);
        Assert.Equal(key.HostKeyAlgorithms.ToArray(), new RsaSha2FirstKeySource(key).HostKeyAlgorithms.ToArray());
    }
}
