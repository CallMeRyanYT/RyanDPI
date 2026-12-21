using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using RyanDPI.Services;

namespace RyanDPI.Vpn
{
    public readonly record struct AmneziaWgParams(
        int Jc,
        int Jmin,
        int Jmax,
        int S1,
        int S2,
        uint H1,
        uint H2,
        uint H3,
        uint H4)
    {
        public bool IsEnabled =>
            Jc > 0 || S1 > 0 || S2 > 0 ||
            (H1 != 0 && H1 != 1) ||
            (H2 != 0 && H2 != 2) ||
            (H3 != 0 && H3 != 3) ||
            (H4 != 0 && H4 != 4);

        public static AmneziaWgParams FromWireGuardConfig(ParsedWireGuardConfig cfg)
        {
            int jc = Math.Clamp(cfg.Jc ?? 0, 0, 12);
            int jmin = Math.Clamp(cfg.Jmin ?? 40, 0, 1280);
            int jmax = Math.Clamp(cfg.Jmax ?? Math.Max(jmin, 70), jmin, 1280);
            int s1 = Math.Clamp(cfg.S1 ?? 0, 0, 1132);
            int s2 = Math.Clamp(cfg.S2 ?? 0, 0, 1188);
            uint h1 = cfg.H1 is > 0 ? cfg.H1.Value : 1u;
            uint h2 = cfg.H2 is > 0 ? cfg.H2.Value : 2u;
            uint h3 = cfg.H3 is > 0 ? cfg.H3.Value : 3u;
            uint h4 = cfg.H4 is > 0 ? cfg.H4.Value : 4u;
            return new AmneziaWgParams(jc, jmin, jmax, s1, s2, h1, h2, h3, h4);
        }
    }

    /// <summary>
    /// Wire-compatible AmneziaWG 1.0 local UDP obfuscation relay.
    /// Allows official upstream sing-box 1.14.x (which speaks standard WireGuard to 127.0.0.1:LocalPort)
    /// to connect seamlessly to AmneziaWG servers bypassing Russian TSPU WireGuard handshake fingerprinting:
    ///   - Sends Jc random junk packets ([Jmin..Jmax] bytes) before every Handshake Initiation (type=1).
    ///   - Prepends S1/S2 random padding bytes to Handshake Initiation / Response.
    ///   - Rewrites WireGuard message type headers (1..4) <-> custom H1..H4 uint32 LE magic values.
    /// </summary>
    public sealed class AmneziaWgUdpObfuscatorProxy : IDisposable
    {
        private readonly AmneziaWgParams _params;
        private readonly UdpClient _localListener;
        private readonly UdpClient _remoteSocket;
        private readonly IPEndPoint _remoteEndpoint;
        private readonly CancellationTokenSource _cts = new();
        private IPEndPoint? _lastClientEndpoint;
        private bool _disposed;

        public int LocalPort { get; }
        public IPEndPoint RemoteEndpoint => _remoteEndpoint;

        public AmneziaWgUdpObfuscatorProxy(string remoteHost, int remotePort, AmneziaWgParams awgParams)
        {
            _params = awgParams;
            var ip = ResolveRemoteIp(remoteHost);
            _remoteEndpoint = new IPEndPoint(ip, remotePort);

            _localListener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            LocalPort = ((IPEndPoint)_localListener.Client.LocalEndPoint!).Port;

            _remoteSocket = new UdpClient(ip.AddressFamily);
            _remoteSocket.Connect(_remoteEndpoint);

            _ = Task.Run(() => PumpLocalToRemoteAsync(_cts.Token));
            _ = Task.Run(() => PumpRemoteToLocalAsync(_cts.Token));
            LogService.Info($"[AmneziaWG] Started local UDP obfuscator 127.0.0.1:{LocalPort} -> {_remoteEndpoint} (Jc={_params.Jc}, S1={_params.S1}, S2={_params.S2}, H1={_params.H1})");
        }

        /// <summary>
        /// Pure, unit-testable AmneziaWG 1.0 outbound packet transformation (standard WireGuard -> AmneziaWG wire format).
        /// </summary>
        public static byte[] TransformOutboundPacket(
            ReadOnlySpan<byte> wgPacket,
            AmneziaWgParams p,
            out List<byte[]> junkPacketsBefore)
        {
            junkPacketsBefore = new List<byte[]>();
            if (wgPacket.Length < 4) return wgPacket.ToArray();

            uint msgType = BinaryPrimitives.ReadUInt32LittleEndian(wgPacket[..4]);
            switch (msgType)
            {
                case 1 when wgPacket.Length == 148:
                    for (int i = 0; i < p.Jc; i++)
                    {
                        int len = p.Jmax > p.Jmin
                            ? RandomNumberGenerator.GetInt32(p.Jmin, p.Jmax + 1)
                            : p.Jmin;
                        if (len <= 0) len = 16;
                        var junk = new byte[len];
                        RandomNumberGenerator.Fill(junk);
                        junkPacketsBefore.Add(junk);
                    }
                    var out1 = new byte[p.S1 + wgPacket.Length];
                    if (p.S1 > 0) RandomNumberGenerator.Fill(out1.AsSpan(0, p.S1));
                    wgPacket.CopyTo(out1.AsSpan(p.S1));
                    BinaryPrimitives.WriteUInt32LittleEndian(out1.AsSpan(p.S1, 4), p.H1);
                    return out1;

                case 2 when wgPacket.Length == 92:
                    var out2 = new byte[p.S2 + wgPacket.Length];
                    if (p.S2 > 0) RandomNumberGenerator.Fill(out2.AsSpan(0, p.S2));
                    wgPacket.CopyTo(out2.AsSpan(p.S2));
                    BinaryPrimitives.WriteUInt32LittleEndian(out2.AsSpan(p.S2, 4), p.H2);
                    return out2;

                case 3 when wgPacket.Length == 64:
                    var out3 = wgPacket.ToArray();
                    BinaryPrimitives.WriteUInt32LittleEndian(out3.AsSpan(0, 4), p.H3);
                    return out3;

                case 4 when wgPacket.Length >= 32:
                    var out4 = wgPacket.ToArray();
                    BinaryPrimitives.WriteUInt32LittleEndian(out4.AsSpan(0, 4), p.H4);
                    return out4;

                default:
                    return wgPacket.ToArray();
            }
        }

        /// <summary>
        /// Pure, unit-testable AmneziaWG 1.0 inbound packet transformation (AmneziaWG wire format -> standard WireGuard).
        /// Returns false for server junk packets so they are dropped cleanly.
        /// </summary>
        public static bool TryTransformInboundPacket(
            ReadOnlySpan<byte> awgPacket,
            AmneziaWgParams p,
            out byte[] wgPacket)
        {
            wgPacket = Array.Empty<byte>();
            if (awgPacket.Length < 32) return false;

            // Type 1: 148 + S1 bytes with H1 at offset S1
            if (awgPacket.Length == 148 + p.S1 &&
                BinaryPrimitives.ReadUInt32LittleEndian(awgPacket.Slice(p.S1, 4)) == p.H1)
            {
                wgPacket = awgPacket.Slice(p.S1).ToArray();
                BinaryPrimitives.WriteUInt32LittleEndian(wgPacket.AsSpan(0, 4), 1u);
                return true;
            }

            // Type 2: 92 + S2 bytes with H2 at offset S2
            if (awgPacket.Length == 92 + p.S2 &&
                BinaryPrimitives.ReadUInt32LittleEndian(awgPacket.Slice(p.S2, 4)) == p.H2)
            {
                wgPacket = awgPacket.Slice(p.S2).ToArray();
                BinaryPrimitives.WriteUInt32LittleEndian(wgPacket.AsSpan(0, 4), 2u);
                return true;
            }

            // Type 3: 64 bytes with H3 at offset 0
            if (awgPacket.Length == 64 &&
                BinaryPrimitives.ReadUInt32LittleEndian(awgPacket[..4]) == p.H3)
            {
                wgPacket = awgPacket.ToArray();
                BinaryPrimitives.WriteUInt32LittleEndian(wgPacket.AsSpan(0, 4), 3u);
                return true;
            }

            // Type 4: >= 32 bytes with H4 at offset 0
            if (awgPacket.Length >= 32 &&
                BinaryPrimitives.ReadUInt32LittleEndian(awgPacket[..4]) == p.H4)
            {
                wgPacket = awgPacket.ToArray();
                BinaryPrimitives.WriteUInt32LittleEndian(wgPacket.AsSpan(0, 4), 4u);
                return true;
            }

            return false;
        }

        private async Task PumpLocalToRemoteAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var rx = await _localListener.ReceiveAsync(ct);
                    _lastClientEndpoint = rx.RemoteEndPoint;

                    var transformed = TransformOutboundPacket(rx.Buffer, _params, out var junk);
                    foreach (var j in junk)
                    {
                        await _remoteSocket.SendAsync(j, ct);
                    }
                    await _remoteSocket.SendAsync(transformed, ct);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch { }
            }
        }

        private async Task PumpRemoteToLocalAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var rx = await _remoteSocket.ReceiveAsync(ct);
                    var target = _lastClientEndpoint;
                    if (target == null) continue;

                    if (TryTransformInboundPacket(rx.Buffer, _params, out var wgBytes))
                    {
                        await _localListener.SendAsync(wgBytes, target, ct);
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch { }
            }
        }

        private static IPAddress ResolveRemoteIp(string host)
        {
            if (IPAddress.TryParse(host, out var ip)) return ip;
            var addrs = System.Net.Dns.GetHostAddresses(host);
            return addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                ?? addrs.FirstOrDefault()
                ?? throw new InvalidOperationException($"Could not resolve AmneziaWG endpoint host '{host}'.");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts.Cancel(); } catch { }
            try { _localListener.Dispose(); } catch { }
            try { _remoteSocket.Dispose(); } catch { }
            try { _cts.Dispose(); } catch { }
        }
    }
}
