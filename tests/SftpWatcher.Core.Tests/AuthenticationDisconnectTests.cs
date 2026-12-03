using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
using SftpWatcher.Core.Sftp;

namespace SftpWatcher.Core.Tests;

public class AuthenticationDisconnectTests
{
    [Theory]
    [InlineData(DisconnectReason.ProtocolError, "The connection was closed by the server: Too many authentication failures (ProtocolError).", true, false, true)]
    [InlineData(DisconnectReason.NoMoreAuthenticationMethodsAvailable, "", true, false, true)]
    [InlineData(DisconnectReason.IllegalUserName, "", true, false, true)]
    [InlineData(DisconnectReason.ProtocolError, "Bad packet length", true, false, false)]
    [InlineData(DisconnectReason.ConnectionLost, "Connection lost", true, false, false)]
    [InlineData(DisconnectReason.ProtocolError, "Too many authentication failures", false, false, false)]
    [InlineData(DisconnectReason.ProtocolError, "Too many authentication failures", true, true, false)]
    public void 段階と切断理由で再試行の可否を分ける(DisconnectReason reason, string message, bool verified, bool authenticated, bool stop)
    {
        var exception = new SshConnectionException(message, reason);
        Assert.Equal(stop, SshNetSftpSession.IsAuthenticationDisconnect(exception, verified, authenticated));
    }
}
