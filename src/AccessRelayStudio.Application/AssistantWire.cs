using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AccessRelayStudio.Application;

public sealed record AssistantRequest(string Operation, JsonElement Arguments, int SchemaVersion = 1);
public sealed record AssistantReply(bool Ok, JsonElement? Result, string? Code = null, string? Message = null, int SchemaVersion = 1);
public static class AssistantWire
{
    public const int MaximumBytes = 1024 * 1024;
    public static string PipeName => "AccessRelayStudio.Mcp." + Convert.ToHexStringLower(SHA256.HashData(
        Encoding.UTF8.GetBytes(Environment.UserDomainName + "\\" + Environment.UserName)))[..24];
    public static async Task WriteAsync(Stream stream, object value, CancellationToken cancellation)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, AssistantJson.Options);
        if (bytes.Length > MaximumBytes) throw new AssistantException("messageTooLarge", "The assistant message exceeds its size limit.");
        byte[] header = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, cancellation); await stream.WriteAsync(bytes, cancellation); await stream.FlushAsync(cancellation);
    }
    public static async Task<JsonElement> ReadAsync(Stream stream, CancellationToken cancellation)
    {
        byte[] header = new byte[4]; await stream.ReadExactlyAsync(header, cancellation);
        int count = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (count is <= 0 or > MaximumBytes) throw new AssistantException("messageTooLarge", "The assistant message exceeds its size limit.");
        byte[] bytes = new byte[count]; await stream.ReadExactlyAsync(bytes, cancellation);
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 }); return document.RootElement.Clone();
    }
    public static TimeSpan RequestTimeout(string operation) => operation switch
    {
        "aiComputeStart" or "aiComputeStop" or "aiTrainingPreview" or "aiTrainingSubmit"
            or "aiTrainingCancel" or "aiTrainingEvaluate" => TimeSpan.FromSeconds(180),
        "aiComputeStatus" => TimeSpan.FromSeconds(30),
        _ => TimeSpan.FromSeconds(15),
    };
    public static async Task<AssistantReply> CallAsync(string operation, object args, CancellationToken cancellation, string? pipeName = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(RequestTimeout(operation) + TimeSpan.FromSeconds(5));
        await using var pipe = new NamedPipeClientStream(".", pipeName ?? PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | (OperatingSystem.IsWindows() ? PipeOptions.None : PipeOptions.CurrentUserOnly));
        try { await pipe.ConnectAsync(5000, timeout.Token); }
        catch (TimeoutException) { throw new AssistantException("studioUnavailable", "Open AccessRelay Studio and enable assistant access in Settings."); }
        if (OperatingSystem.IsWindows())
        {
            // .NET's CurrentUserOnly client compares token Owner, which can be the Administrators group.
            // Our server is owned/ACL'd to the actual user SID; compare that exact identity instead.
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var owner = PipesAclExtensions.GetAccessControl(pipe).GetOwner(typeof(System.Security.Principal.SecurityIdentifier));
            if (identity.User is null || !identity.User.Equals(owner))
                throw new AssistantException("endpointIdentity", "The assistant endpoint is not owned by this Windows user.");
        }
        await WriteAsync(pipe, new AssistantRequest(operation, JsonSerializer.SerializeToElement(args, AssistantJson.Options)), timeout.Token);
        var reply = AssistantJson.Read<AssistantReply>(await ReadAsync(pipe, timeout.Token));
        // DisconnectNamedPipe discards unread reply bytes on Windows. Acknowledge the complete frame first.
        await pipe.WriteAsync(new byte[] { 0xAC }, timeout.Token); await pipe.FlushAsync(timeout.Token);
        if (reply.SchemaVersion != 1) throw new AssistantException("protocolVersion", "Update the MCP bridge to match the running Studio installation.");
        return reply;
    }
}

public sealed class AssistantPipeServer : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private readonly string _name;
    private readonly Func<AssistantRequest, CancellationToken, Task<object?>> _dispatch;
    private NamedPipeServerStream _listener;
    public AssistantPipeServer(Func<AssistantRequest, CancellationToken, Task<object?>> dispatch, string? pipeName = null)
    {
        _dispatch = dispatch; _name = pipeName ?? AssistantWire.PipeName;
        _listener = Create(); _worker = RunAsync();
    }
    private NamedPipeServerStream Create() => LocalAssistantPipe.Create(_name);
    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await _listener.WaitForConnectionAsync(_stop.Token);
                using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token); readDeadline.CancelAfter(TimeSpan.FromSeconds(15));
                CancellationTokenSource? workDeadline = null;
                AssistantReply reply;
                try
                {
                    var request = AssistantJson.Read<AssistantRequest>(await AssistantWire.ReadAsync(_listener, readDeadline.Token));
                    if (request.SchemaVersion != 1) throw new AssistantException("protocolVersion", "Update the MCP bridge to match the running Studio installation.");
                    workDeadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    workDeadline.CancelAfter(AssistantWire.RequestTimeout(request.Operation));
                    using var requestStop = CancellationTokenSource.CreateLinkedTokenSource(workDeadline.Token);
                    using var probeStop = CancellationTokenSource.CreateLinkedTokenSource(workDeadline.Token);
                    // A connection carries one request. EOF (or extra bytes) cancels work immediately.
                    var probe = _listener.ReadAsync(new byte[1], probeStop.Token).AsTask();
                    var work = _dispatch(request, requestStop.Token);
                    object? result;
                    try
                    {
                        if (await Task.WhenAny(work, probe) == probe) requestStop.Cancel();
                        result = await work; requestStop.Token.ThrowIfCancellationRequested();
                    }
                    finally
                    {
                        probeStop.Cancel();
                        try { await probe; } catch (Exception error) when (error is IOException or OperationCanceledException) { }
                    }
                    reply = new(true, JsonSerializer.SerializeToElement(result, AssistantJson.Options));
                }
                catch (AssistantException error) { reply = new(false, null, error.Code, error.Message); }
                catch (OperationCanceledException) { reply = new(false, null, "cancelled", "The assistant request was cancelled or timed out."); }
                catch (Exception error) when (error is JsonException or ArgumentException or InvalidDataException)
                { reply = new(false, null, "invalidRequest", "The assistant request is malformed or outside its bounds."); }
                catch (Exception) { reply = new(false, null, "requestFailed", "The request could not finish. Inspect its state in Studio before retrying."); }
                using var replyDeadline = workDeadline ?? readDeadline;
                await AssistantWire.WriteAsync(_listener, reply, replyDeadline.Token);
                var acknowledgement = new byte[1];
                await _listener.ReadExactlyAsync(acknowledgement, replyDeadline.Token);
                if (acknowledgement[0] != 0xAC) throw new IOException("The assistant response was not acknowledged.");
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
            finally
            {
                if (!_stop.IsCancellationRequested)
                {
                    // EOF changes IsConnected to false but leaves a broken instance that still needs Disconnect.
                    try { _listener.Disconnect(); } catch (Exception error) when (error is IOException or InvalidOperationException) { }
                }
            }
        }
    }
    public async ValueTask DisposeAsync()
    { _stop.Cancel(); _listener.Dispose(); try { await _worker; } catch (OperationCanceledException) { } _stop.Dispose(); }
}

static class LocalAssistantPipe
{
    internal static NamedPipeServerStream Create(string name)
    {
        if (name.Length is < 1 or > 120 || name.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '-' or '_')))
            throw new AssistantException("pipeName", "Invalid local assistant pipe name.");
        if (!OperatingSystem.IsWindows()) return new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        string sid = identity.User?.Value ?? throw new IOException("Windows user identity is unavailable.");
        // Explicit owner/DACL plus PIPE_REJECT_REMOTE_CLIENTS: a normal named pipe can otherwise be reached over SMB.
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW($"O:{sid}D:P(A;;GA;;;{sid})", 1, out var descriptor, out _))
            throw new IOException("Windows could not restrict assistant pipe access.");
        try
        {
            var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            var handle = CreateNamedPipeW(@"\\.\pipe\" + name, 0x3 | 0x40000000 | 0x80000, 0x8, 1, 65536, 65536, 0, ref attributes);
            if (handle.IsInvalid) { handle.Dispose(); throw new IOException("The private assistant endpoint is unavailable or already owned by another Studio instance."); }
            return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
        }
        finally { LocalFree(descriptor); }
    }
    [StructLayout(LayoutKind.Sequential)] struct SecurityAttributes { public int Length; public nint Descriptor; public int Inherit; }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string descriptor, uint revision, out nint security, out uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern SafePipeHandle CreateNamedPipeW(string name, uint openMode, uint pipeMode, uint instances, uint outputSize, uint inputSize, uint timeout, ref SecurityAttributes attributes);
    [DllImport("kernel32.dll")] static extern nint LocalFree(nint memory);
}
