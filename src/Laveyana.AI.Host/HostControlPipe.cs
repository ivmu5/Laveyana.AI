using System.IO.Pipes;
using Laveyana.AI.Client;

namespace Laveyana.AI.Host;

/// <summary>Separate owner-only lifecycle control; data-plane credentials are never sent through it.</summary>
internal static class HostControlPipe
{
    private const byte ProtocolVersion = 1;
    public const byte Ping = 1;
    public const byte Stop = 2;
    private const int MessageLength = 18;

    private static string PipeName(AiInstallationManifest manifest) =>
        $"Laveyana.AI.Control.{manifest.InstallationId:N}";

    public static async Task<bool> SendAsync(
        AiInstallationManifest manifest,
        byte operation,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeoutMilliseconds);
        try
        {
            await using var pipe = new NamedPipeClientStream(".", PipeName(manifest),
                PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            var expected = CreateMessage(manifest.InstallationId, operation);
            await pipe.WriteAsync(expected, deadline.Token).ConfigureAwait(false);
            await pipe.FlushAsync(deadline.Token).ConfigureAwait(false);
            var actual = new byte[MessageLength];
            await pipe.ReadExactlyAsync(actual, deadline.Token).ConfigureAwait(false);
            return actual.AsSpan().SequenceEqual(expected);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }

    /// <summary>Runs a persistent control listener until shutdown is requested or cancelled.</summary>
    public static async Task ListenAsync(AiInstallationManifest manifest, CancellationToken stoppingToken)
    {
        var options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
        if (OperatingSystem.IsWindows())
        {
            options |= PipeOptions.FirstPipeInstance;
        }

        await using var pipe = new NamedPipeServerStream(PipeName(manifest), PipeDirection.InOut,
            1, PipeTransmissionMode.Byte, options);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException) when (!OperatingSystem.IsWindows())
                {
                    continue;
                }

                bool stop = false;
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    deadline.CancelAfter(TimeSpan.FromSeconds(2));
                    var message = new byte[MessageLength];
                    await pipe.ReadExactlyAsync(message, deadline.Token).ConfigureAwait(false);
                    var operation = message[1];
                    if (operation is Ping or Stop &&
                        message.AsSpan().SequenceEqual(CreateMessage(manifest.InstallationId, operation)))
                    {
                        // Acknowledge before stopping, then allow the client to consume the reply.
                        await pipe.WriteAsync(message, deadline.Token).ConfigureAwait(false);
                        await pipe.FlushAsync(deadline.Token).ConfigureAwait(false);
                        stop = operation == Stop;
                        try
                        {
                            await pipe.ReadAsync(new byte[1], deadline.Token).ConfigureAwait(false);
                        }
                        catch (Exception exception) when (exception is IOException or OperationCanceledException)
                        {
                            // A closed or stalled peer cannot prevent cooperative shutdown.
                        }
                    }
                }
                catch (Exception exception) when (exception is IOException or OperationCanceledException)
                {
                    // Ignore a malformed/disconnected control peer.
                }
                finally
                {
                    pipe.Disconnect();
                }

                if (stop)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown while accepting.
        }
    }

    private static byte[] CreateMessage(Guid installationId, byte operation)
    {
        var message = new byte[MessageLength];
        message[0] = ProtocolVersion;
        message[1] = operation;
        installationId.TryWriteBytes(message.AsSpan(2));
        return message;
    }
}
