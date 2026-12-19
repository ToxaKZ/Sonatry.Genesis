using System.Net;
using System.Net.Sockets;

sealed class UdpRelay : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly UdpClient udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly IPEndPoint server;
    private readonly Random random;
    private IPEndPoint? client;
    private int packets, dropped, pending, peak;
    private bool waitForFirstDelta = true;

    public int Port => ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
    public int DroppedBaseline { get; private set; }
    public string Report => $"packets={packets} lost={dropped} baselineLost={DroppedBaseline} maxInFlight={peak}";

    public UdpRelay(IPEndPoint server, int seed)
    {
        this.server = server;
        random = new(seed);
        _ = Pump();
    }

    private async Task Pump()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var packet = await udp.ReceiveAsync(stop.Token);
                IPEndPoint? destination;
                if (packet.RemoteEndPoint.Equals(server))
                {
                    destination = client;
                    if (waitForFirstDelta && ContainsMessage(packet.Buffer, 19))
                    {
                        DroppedBaseline++;
                        continue;
                    }
                    if (ContainsMessage(packet.Buffer, 26))
                        waitForFirstDelta = false;
                }
                else if (client is null || packet.RemoteEndPoint.Equals(client))
                {
                    client = packet.RemoteEndPoint;
                    destination = server;
                }
                else
                    continue;

                if (destination is null)
                    continue;
                packets++;
                if (random.Next(100) < 5 || Volatile.Read(ref pending) >= 128)
                {
                    dropped++;
                    continue;
                }
                peak = Math.Max(peak, Interlocked.Increment(ref pending));
                _ = Forward(packet.Buffer, destination, stop.Token);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }

    private static bool ContainsMessage(byte[] packet, byte type)
    {
        // Wire's magic, protocol version, and message discriminator appear unchanged in a local UDP packet.
        for (int i = 0; i + 3 < packet.Length; i++)
            if (packet[i] == 0x4e && packet[i + 1] == 0x47 && packet[i + 2] == 1 && packet[i + 3] == type)
                return true;
        return false;
    }

    private async Task Forward(byte[] bytes, IPEndPoint destination, CancellationToken cancellation)
    {
        try
        {
            await Task.Delay(75, cancellation);
            await udp.SendAsync(bytes, destination, cancellation);
        }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or SocketException) { }
        finally { Interlocked.Decrement(ref pending); }
    }

    public void Dispose()
    {
        stop.Cancel();
        udp.Dispose();
        stop.Dispose();
    }
}
