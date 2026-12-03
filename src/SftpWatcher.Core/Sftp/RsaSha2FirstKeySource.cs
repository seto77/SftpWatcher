using Renci.SshNet;
using Renci.SshNet.Security;

namespace SftpWatcher.Core.Sftp;

internal sealed class RsaSha2FirstKeySource(IPrivateKeySource source) : IPrivateKeySource
{
    // 元の署名器を共有し、生の RSA 鍵の SHA-1 候補だけを末尾へ移す。
    public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms { get; } =
        source.HostKeyAlgorithms.OrderBy(algorithm => algorithm.Name == "ssh-rsa").ToArray();
}
