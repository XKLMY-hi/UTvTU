using System.Net;
using System.Net.Sockets;
using Xunit;

namespace OpenUtau.Core.Voicevox {
    public class VoicevoxConnectionTests {
        [Fact]
        public void RefusedConnectionStartsCooldownWithoutTouchingSharedClient() {
            // Reserve a loopback port without listening. No installed engine is contacted.
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var request = new VoicevoxURL { host = socket.LocalEndPoint!.ToString()!, method = "GET", path = "/singers" };
            var client = new VoicevoxClient();
            Assert.False(client.IsInCooldown);
            Assert.NotNull(Assert.Throws<VoicevoxException>(() => client.SendRequest(request)).InnerException);
            Assert.True(client.IsInCooldown);
            Assert.Null(Assert.Throws<VoicevoxException>(() => client.SendRequest(request)).InnerException);
        }
    }
}
