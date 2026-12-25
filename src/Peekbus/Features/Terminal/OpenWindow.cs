using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Peekbus.Features.Terminal;

public static class OpenWindow
{
    private const int MostBytes = 8192;
    private const int ConnectMilliseconds = 300;
    private static readonly TimeSpan AnswerWait = TimeSpan.FromSeconds(3);
    private const byte Accepted = 1;

    private static string NameFor(string home) => !OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } own && Path.IsPathFullyQualified(own) ? Path.Combine(own, ShortName(home)) : ShortName(home);

    private static string ShortName(string home) => $"peekbus-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{Environment.UserName}\n{Path.GetFullPath(home)}")))[..16]}";

    public static bool HandOver(string home, OpenRequest request) => MayBeOpen(home) && Send(home, request).GetAwaiter().GetResult();

    private static bool MayBeOpen(string home) => OperatingSystem.IsWindows() ? File.Exists($@"\\.\pipe\{NameFor(home)}") : File.Exists(NameFor(home) is var name && Path.IsPathRooted(name) ? name : Path.Combine(Path.GetTempPath(), $"CoreFxPipe_{name}"));

    private static async Task<bool> Send(string home, OpenRequest request)
    {
        try
        {
            using var limit = new CancellationTokenSource(AnswerWait);
            await using var pipe = new NamedPipeClientStream(".", NameFor(home), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(ConnectMilliseconds, limit.Token);
            var text = Encoding.UTF8.GetBytes($"{request.Name}\0{request.Folder}\0\n");
            if (text.Length > MostBytes) return false;
            await pipe.WriteAsync(text, limit.Token);
            var answer = new byte[1];
            return await pipe.ReadAsync(answer, limit.Token) == 1 && answer[0] == Accepted;
        }
        catch (Exception closed) when (closed is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException or SocketException)
        {
            return false;
        }
    }

    public static async Task Listen(string home, Action<OpenRequest> asked, CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(NameFor(home), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(cancel);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                limit.CancelAfter(AnswerWait);
                if (await Read(pipe, limit.Token) is not { } request) continue;
                asked(request);
                await pipe.WriteAsync(new[] { Accepted }, limit.Token);
                await pipe.ReadAtLeastAsync(new byte[1], 1, false, limit.Token);
            }
            catch (Exception ended) when (ended is IOException or OperationCanceledException && !cancel.IsCancellationRequested)
            {
                await Task.Delay(ConnectMilliseconds, CancellationToken.None);
            }
            catch (Exception refused) when (refused is OperationCanceledException or UnauthorizedAccessException or SocketException)
            {
                return;
            }
        }
    }

    private static async Task<OpenRequest?> Read(Stream pipe, CancellationToken cancel)
    {
        var buffer = new byte[MostBytes];
        var length = 0;
        while (length < MostBytes)
        {
            var read = await pipe.ReadAsync(buffer.AsMemory(length), cancel);
            if (read == 0) return null;
            length += read;
            if (buffer[length - 1] != '\n') continue;
            var parts = Encoding.UTF8.GetString(buffer, 0, length).Split('\0');
            return parts.Length == 3 ? new OpenRequest(parts[0], parts[1]) : null;
        }
        return null;
    }
}
