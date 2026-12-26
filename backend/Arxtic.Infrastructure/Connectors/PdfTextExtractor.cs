using System.Diagnostics;
using System.Text;
using Arxtic.Application.Connectors;
using Arxtic.Application.Sources;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Arxtic.Infrastructure.Connectors;

/// <summary>
/// Reads a PDF's text (<see cref="DocumentParser.ParsePdf"/>) in a child process: the backend's own entry point run
/// with <see cref="ChildArgument"/>, with a hard heap limit (<c>DOTNET_GCHeapHardLimit</c>,
/// <c>Sources:Pdf:MaxMemoryBytes</c>), killed after <c>Sources:Pdf:ExtractTimeout</c>, and with none of the server's
/// environment (no settings, no secrets). Whatever the PDF library does with a crafted PDF, the server's own memory is
/// untouched. With <c>Sources:Pdf:Isolation=None</c> it reads in this process instead.
/// </summary>
public sealed class PdfTextExtractor
{
    /// <summary>The backend's argument that makes it read one PDF from stdin and write its text to stdout.</summary>
    public const string ChildArgument = "extract-pdf-text";

    /// <summary>The child's answer: text follows.</summary>
    private const byte TextMark = (byte)'T';

    /// <summary>The child's answer: the PDF isn't read, and why follows.</summary>
    private const byte RefusalMark = (byte)'R';

    /// <summary>The child ran out of its heap.</summary>
    private const int OutOfMemoryExit = 4;

    /// <summary>The child failed otherwise.</summary>
    private const int FailedExit = 3;

    /// <summary>The most the child may write: the text, cut at the output cap, in UTF-8.</summary>
    private const int MaxAnswerBytes = 4 * (DocumentParser.MaxOutputChars + 2) + 1;

    /// <summary>What the child keeps of the server's environment: what the .NET host needs to start.</summary>
    private static readonly string[] KeptEnvironment = ["PATH", "HOME", "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64", "TMPDIR"];

    private readonly PdfSourceOptions _options;
    private readonly ILogger<PdfTextExtractor> _logger;
    private readonly SemaphoreSlim _slots;

    public PdfTextExtractor(IOptions<SourcesOptions> options, ILogger<PdfTextExtractor> logger)
    {
        _options = options.Value.Pdf;
        _logger = logger;
        _slots = new SemaphoreSlim(_options.MaxConcurrentExtractions, _options.MaxConcurrentExtractions);
    }

    /// <summary>The PDF's text, as <see cref="DocumentParser.ParsePdf"/> gives it.</summary>
    /// <exception cref="SourceReadException">The PDF isn't read, with a message for the person.</exception>
    public async Task<string> ExtractAsync(byte[] pdf, CancellationToken cancellationToken)
    {
        await _slots.WaitAsync(cancellationToken);
        try
        {
            if (_options.Isolation == PdfIsolation.None)
                return DocumentParser.ParsePdf(new MemoryStream(pdf), cancellationToken);
            return await InChildAsync(pdf, cancellationToken);
        }
        finally
        {
            _slots.Release();
        }
    }

    private async Task<string> InChildAsync(byte[] pdf, CancellationToken cancellationToken)
    {
        var command = ChildCommand()
            ?? throw Unavailable("the backend's entry point (Arxtic.Api.dll) wasn't found next to the server");
        var start = new ProcessStartInfo
        {
            FileName = command.FileName,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        foreach (var argument in command.Arguments)
            start.ArgumentList.Add(argument);
        start.ArgumentList.Add(ChildArgument);
        start.Environment.Clear();
        foreach (var (name, value) in ChildEnvironment(Environment.GetEnvironmentVariables(), _options.MaxMemoryBytes))
            start.Environment[name] = value;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.ExtractTimeout);
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw Unavailable(e.Message);
        }

        try
        {
            var answer = ReadCappedAsync(process.StandardOutput.BaseStream, MaxAnswerBytes, timeout.Token);
            var errors = ReadCappedAsync(process.StandardError.BaseStream, 4096, timeout.Token);
            try
            {
                await process.StandardInput.BaseStream.WriteAsync(pdf, timeout.Token);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // The child stopped reading (it failed or ran out of memory): its exit code says how.
            }
            var output = await answer;
            var diagnostics = await errors;
            await process.WaitForExitAsync(timeout.Token);
            return Answer(process.ExitCode, output, diagnostics);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SourceReadException(
                $"PDF isn't read: reading it took more than {(int)_options.ExtractTimeout.TotalSeconds} seconds.");
        }
        finally
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // It exited meanwhile.
                }
            }
        }
    }

    private string Answer(int exitCode, byte[]? output, byte[]? diagnostics)
    {
        if (exitCode == 0 && output is [TextMark, ..])
            return Encoding.UTF8.GetString(output, 1, output.Length - 1);
        if (exitCode == 0 && output is [RefusalMark, ..])
            throw new SourceReadException(Encoding.UTF8.GetString(output, 1, output.Length - 1));
        // A crash on the heap limit is an abort (134); one the child caught is OutOfMemoryExit.
        if (exitCode is OutOfMemoryExit or 134 or 137)
            throw new SourceReadException("PDF isn't read: it needs more memory to read than this server allows.");
        _logger.LogWarning("Reading a PDF in a child process failed with exit code {ExitCode}{Answer}: {Diagnostics}",
            exitCode, output is null ? " (its answer was too long)" : "",
            diagnostics is null ? "" : Encoding.UTF8.GetString(diagnostics).ReplaceLineEndings(" "));
        throw new SourceReadException("PDF couldn't be read.");
    }

    private SourceReadException Unavailable(string why)
    {
        _logger.LogError("PDFs can't be read in a child process ({Why}). Sources:Pdf:Isolation=None reads them in the server.", why);
        return new SourceReadException("PDF couldn't be read: reading PDFs isn't available on this server.");
    }

    /// <summary>At most <paramref name="cap"/> bytes of the stream, or null when it holds more (read to its end).</summary>
    private static async Task<byte[]?> ReadCappedAsync(Stream stream, int cap, CancellationToken cancellationToken)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        var over = false;
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (over)
                continue;
            if (buffer.Length + read > cap)
                over = true;
            else
                buffer.Write(chunk, 0, read);
        }
        return over ? null : buffer.ToArray();
    }

    /// <summary>How to run the backend's entry point: its apphost, or the .NET host with <c>Arxtic.Api.dll</c>.</summary>
    internal static (string FileName, IReadOnlyList<string> Arguments)? ChildCommand()
    {
        var entry = Path.Combine(AppContext.BaseDirectory, "Arxtic.Api.dll");
        if (!File.Exists(entry))
            return null;
        var host = Environment.ProcessPath;
        if (host is not null)
        {
            var name = Path.GetFileNameWithoutExtension(host);
            if (name.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                return (host, [entry]);
            if (name.Equals("Arxtic.Api", StringComparison.OrdinalIgnoreCase))
                return (host, []);
        }
        var root = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        var dotnet = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        if (!string.IsNullOrEmpty(root) && File.Exists(Path.Combine(root, dotnet)))
            return (Path.Combine(root, dotnet), [entry]);
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (directory.Length > 0 && File.Exists(Path.Combine(directory, dotnet)))
                return (Path.Combine(directory, dotnet), [entry]);
        }
        return null;
    }

    /// <summary>
    /// The child's whole environment: what the .NET host needs, the heap limit, workstation GC, and no diagnostics
    /// (no IPC socket in a read-only container). Nothing else of the server's (settings, secrets) is passed on.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> ChildEnvironment(System.Collections.IDictionary server, long maxMemoryBytes)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in KeptEnvironment)
        {
            if (server[name] is string value && value.Length > 0)
                environment[name] = value;
        }
        environment["DOTNET_GCHeapHardLimit"] = $"0x{maxMemoryBytes:X}";
        environment["DOTNET_gcServer"] = "0";
        environment["DOTNET_GCgen0size"] = "0x1000000";
        environment["DOTNET_EnableDiagnostics"] = "0";
        environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        environment["DOTNET_NOLOGO"] = "1";
        return environment;
    }

    /// <summary>
    /// The child: reads one PDF from <paramref name="input"/> and writes <see cref="TextMark"/> and its text, or
    /// <see cref="RefusalMark"/> and why it isn't read, to <paramref name="output"/>. The exit code is 0, or
    /// <see cref="OutOfMemoryExit"/> or <see cref="FailedExit"/>.
    /// </summary>
    public static int RunChild(Stream input, Stream output, TextWriter errors)
    {
        // Allocated before the PDF is read, so a refusal can still be written on a full heap.
        var outOfMemory = Encoding.UTF8.GetBytes("PDF isn't read: it needs more memory to read than this server allows.");
        try
        {
            var pdf = new MemoryStream();
            var chunk = new byte[64 * 1024];
            int read;
            while ((read = input.Read(chunk)) > 0)
            {
                if (pdf.Length + read > IDocumentParser.MaxFileBytes)
                    return Write(output, RefusalMark, Encoding.UTF8.GetBytes("PDF isn't read: it is larger than 10 MB."));
                pdf.Write(chunk, 0, read);
            }
            pdf.Position = 0;
            string text;
            try
            {
                text = DocumentParser.ParsePdf(pdf, CancellationToken.None);
            }
            catch (SourceReadException refused)
            {
                return Write(output, RefusalMark, Encoding.UTF8.GetBytes(refused.Message));
            }
            // The caller cuts past the cap (and says so): one character more is all it needs to see.
            if (text.Length > DocumentParser.MaxOutputChars + 1)
                text = text[..(DocumentParser.MaxOutputChars + 1)];
            return Write(output, TextMark, Encoding.UTF8.GetBytes(text));
        }
        catch (OutOfMemoryException)
        {
            try
            {
                Write(output, RefusalMark, outOfMemory);
                return 0;
            }
            catch (OutOfMemoryException)
            {
                return OutOfMemoryExit;
            }
        }
        catch (Exception e)
        {
            errors.WriteLine(e.GetType().FullName);
            return FailedExit;
        }
    }

    private static int Write(Stream output, byte mark, byte[] body)
    {
        output.WriteByte(mark);
        output.Write(body);
        output.Flush();
        return 0;
    }
}
