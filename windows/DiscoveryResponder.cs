using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace NuvioDrop.Windows;

internal sealed class DiscoveryResponder : IDisposable
{
    private const int DiscoveryPort = 43870;
    private const int RequestLength = 320;
    private const int NonceLength = 32;
    private static ReadOnlySpan<byte> Magic => "NUVIODROP1 "u8;

    private readonly Socket requests;
    private readonly Socket replies;
    private readonly int interfaceIndex;
    private readonly uint mask;
    private readonly uint subnet;
    private readonly string endpointDetails;
    private readonly Func<bool> nearby;

    internal static DiscoveryResponder? Start(IPAddress address, int index, int prefixLength,
        string name, int port, string pin, Func<bool> nearby)
    {
        if (prefixLength is < 1 or > 30) return null;
        try { return new DiscoveryResponder(address, index, prefixLength, name, port, pin, nearby); }
        catch (SocketException error)
        {
            Trace.TraceWarning($"NuvioDrop UDP discovery could not start: {error.SocketErrorCode}");
            return null;
        }
    }

    private DiscoveryResponder(IPAddress address, int index, int prefixLength,
        string name, int port, string pin, Func<bool> nearby)
    {
        interfaceIndex = index;
        mask = uint.MaxValue << (32 - prefixLength);
        subnet = BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes()) & mask;
        endpointDetails = FormattableString.Invariant($"\n{name}\n{port}\n{pin}\n");
        this.nearby = nearby;
        requests = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        Socket? replySocket = null;
        try
        {
            requests.ExclusiveAddressUse = true;
            requests.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            requests.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
            replySocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            replySocket.Bind(new IPEndPoint(address, 0));
            replies = replySocket;
        }
        catch
        {
            replySocket?.Dispose();
            requests.Dispose();
            throw;
        }
        _ = ListenAsync();
    }

    private async Task ListenAsync()
    {
        byte[] buffer = new byte[RequestLength + 1];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        long nextReply = long.MinValue;
        while (true)
        {
            try
            {
                var packet = await requests.ReceiveMessageFromAsync(buffer.AsMemory(), SocketFlags.None, any)
                    .ConfigureAwait(false);
                if (packet.ReceivedBytes != RequestLength || packet.PacketInformation.Interface != interfaceIndex ||
                    packet.RemoteEndPoint is not IPEndPoint remote || !FromLocalSubnet(remote.Address)) continue;
                string? challenge = ReadChallenge(buffer.AsSpan(0, RequestLength));
                long now = Environment.TickCount64;
                if (challenge == null || now < nextReply) continue;

                byte[] reply = Encoding.UTF8.GetBytes(challenge + endpointDetails + (nearby() ? "1" : "0"));
                // An answer never exceeds the padded request, even on a network that permits source spoofing.
                if (reply.Length > RequestLength) continue;
                nextReply = now + 30;
                await replies.SendToAsync(reply.AsMemory(), SocketFlags.None, remote).ConfigureAwait(false);
            }
            catch (ObjectDisposedException) { return; }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.OperationAborted) { return; }
            catch (SocketException error) when (error.SocketErrorCode is SocketError.MessageSize or
                SocketError.ConnectionReset or SocketError.NetworkUnreachable or SocketError.HostUnreachable) { }
            catch (SocketException error)
            {
                Trace.TraceWarning($"NuvioDrop UDP discovery stopped: {error.SocketErrorCode}");
                Dispose();
                return;
            }
        }
    }

    private bool FromLocalSubnet(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out int length) || length != bytes.Length) return false;
        uint ip = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        return (ip & mask) == subnet && ip != subnet && ip != (subnet | ~mask);
    }

    private static string? ReadChallenge(ReadOnlySpan<byte> request)
    {
        int end = Magic.Length + NonceLength;
        if (!request.StartsWith(Magic) || request[end..].ContainsAnyExcept((byte)0)) return null;
        foreach (byte value in request[Magic.Length..end])
        {
            if (value is not (>= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f')) return null;
        }
        return Encoding.ASCII.GetString(request[..end]);
    }

    public void Dispose()
    {
        requests.Dispose();
        replies.Dispose();
    }
}
