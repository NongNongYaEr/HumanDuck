using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace HumanDuck;

internal readonly record struct AppleArkitLiveLinkSubject(IPAddress Sender, string Device, string Name)
{
    internal bool Matches(AppleArkitLiveLinkSubject other) => Sender.Equals(other.Sender) &&
        string.Equals(Device, other.Device, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);
}

internal sealed record AppleArkitLiveLinkSample(AppleArkitLiveLinkSubject Subject, AppleArkitLiveLinkFrame Frame,
    long Sequence, long ReceiptTimestamp);
internal sealed record AppleArkitLiveLinkStats(long Accepted, long Malformed, long WrongSender, long OutOfOrder,
    long TimestampResets, long SubjectLimitDrops);

internal sealed class AppleArkitLiveLinkSession : IAsyncDisposable
{
    internal const int DefaultPort = 11111;
    private const int SubjectLimit = 16;
    private static readonly TimeSpan SubjectTimeout = TimeSpan.FromSeconds(1);
    private readonly object gate = new();
    private readonly Socket socket;
    private readonly IPAddress? allowedSender;
    private readonly CancellationTokenSource stop = new();
    private readonly List<AppleArkitLiveLinkSample> subjects = [];
    private readonly Task receiver;
    private AppleArkitLiveLinkSubject? selected;
    private Task? shutdown;
    private SocketError? failure;
    private bool stopping;
    private long accepted, malformed, wrongSender, outOfOrder, timestampResets, subjectLimitDrops;

    private AppleArkitLiveLinkSession(Socket socket, IPAddress? allowedSender)
    {
        this.socket = socket;
        this.allowedSender = allowedSender;
        Endpoint = (IPEndPoint)socket.LocalEndPoint!;
        receiver = ReceiveAsync();
    }

    internal IPEndPoint Endpoint { get; }
    internal SocketError? Failure { get { lock (gate) return failure; } }
    internal AppleArkitLiveLinkStats Stats => new(Interlocked.Read(ref accepted), Interlocked.Read(ref malformed),
        Interlocked.Read(ref wrongSender), Interlocked.Read(ref outOfOrder), Interlocked.Read(ref timestampResets),
        Interlocked.Read(ref subjectLimitDrops));

    internal static AppleArkitLiveLinkSession Start(IPAddress bindAddress, int port = DefaultPort, IPAddress? allowedSender = null)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        if (bindAddress.AddressFamily != AddressFamily.InterNetwork ||
            allowedSender is not null && allowedSender.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("ARKit Live Link 需要 IPv4 地址。");
        var endpoint = new IPEndPoint(bindAddress, port);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.ExclusiveAddressUse = true;
            socket.Bind(endpoint);
            return new(socket, allowedSender);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal AppleArkitLiveLinkSubject[] Subjects()
    {
        lock (gate)
        {
            if (stopping || failure.HasValue)
                return [];
            long now = Stopwatch.GetTimestamp();
            return subjects.Where(sample => IsCurrent(sample, now) || IsSelected(sample.Subject))
                .Select(sample => sample.Subject).ToArray();
        }
    }

    internal bool SelectSubject(AppleArkitLiveLinkSubject? subject)
    {
        lock (gate)
        {
            if (stopping || failure.HasValue)
                return false;
            if (subject is null)
            {
                selected = null;
                return true;
            }
            int index = IndexOf(subject.Value);
            if (index < 0)
                return false;
            selected = subjects[index].Subject;
            return true;
        }
    }

    internal AppleArkitLiveLinkSample? Latest
    {
        get
        {
            lock (gate)
            {
                if (stopping || failure.HasValue || selected is not { } subject)
                    return null;
                int index = IndexOf(subject);
                return index >= 0 && IsCurrent(subjects[index], Stopwatch.GetTimestamp()) ? subjects[index] : null;
            }
        }
    }

    private async Task ReceiveAsync()
    {
        byte[] buffer = new byte[AppleArkitLiveLinkFrame.MaximumBytes + 1];
        var any = new IPEndPoint(IPAddress.Any, 0);
        while (!stop.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await socket.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, any, stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.MessageSize)
            {
                Interlocked.Increment(ref malformed);
                continue;
            }
            catch (SocketException error)
            {
                lock (gate)
                    failure = error.SocketErrorCode;
                break;
            }
            var sender = ((IPEndPoint)result.RemoteEndPoint).Address;
            if (allowedSender is not null && !allowedSender.Equals(sender))
            {
                Interlocked.Increment(ref wrongSender);
                continue;
            }
            var frame = AppleArkitLiveLinkFrame.Decode(buffer.AsSpan(0, result.ReceivedBytes));
            if (frame is null)
            {
                Interlocked.Increment(ref malformed);
                continue;
            }
            Accept(new(sender, frame.Device, frame.Subject), frame);
        }
    }

    private void Accept(AppleArkitLiveLinkSubject subject, AppleArkitLiveLinkFrame frame)
    {
        long now = Stopwatch.GetTimestamp();
        lock (gate)
        {
            if (stopping)
                return;
            int index = IndexOf(subject);
            if (index >= 0)
            {
                var previous = subjects[index];
                if (!IsCurrent(previous, now))
                    Interlocked.Increment(ref timestampResets);
                else if (frame.CaptureSeconds <= previous.Frame.CaptureSeconds)
                {
                    Interlocked.Increment(ref outOfOrder);
                    return;
                }
                subjects[index] = new(previous.Subject, frame, Interlocked.Increment(ref accepted), now);
                return;
            }
            if (subjects.Count == SubjectLimit)
            {
                int replace = subjects.FindIndex(sample => !IsCurrent(sample, now) && !IsSelected(sample.Subject));
                if (replace < 0)
                {
                    Interlocked.Increment(ref subjectLimitDrops);
                    return;
                }
                subjects.RemoveAt(replace);
            }
            subjects.Add(new(subject, frame, Interlocked.Increment(ref accepted), now));
        }
    }

    private int IndexOf(AppleArkitLiveLinkSubject subject) => subjects.FindIndex(sample => sample.Subject.Matches(subject));
    private bool IsSelected(AppleArkitLiveLinkSubject subject) => selected is { } current && subject.Matches(current);
    private static bool IsCurrent(AppleArkitLiveLinkSample sample, long now) =>
        Stopwatch.GetElapsedTime(sample.ReceiptTimestamp, now) < SubjectTimeout;

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            stopping = true;
            return new(shutdown ??= StopAsync());
        }
    }

    private async Task StopAsync()
    {
        try
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await receiver.ConfigureAwait(false);
        }
        finally
        {
            socket.Dispose();
            stop.Dispose();
            lock (gate)
            {
                selected = null;
                subjects.Clear();
            }
        }
    }
}
