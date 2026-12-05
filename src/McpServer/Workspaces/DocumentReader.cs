using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace McpServer.Workspaces;

internal static partial class DocumentReader
{
    public const int MaxBytes = 4 * 1024 * 1024;
    private const int MaxText = 120_000;
    private const int PassageSize = 1200;
    private static readonly SemaphoreSlim ParserSlot = new(1, 1);

    public static string ValidateName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 180 || name.Any(char.IsControl) ||
            name.Contains('/') || name.Contains('\\'))
            throw new WorkspaceError(400, "Provide a filename of up to 180 characters.");
        if (Path.GetExtension(name).ToLowerInvariant() is not (".txt" or ".md" or ".pdf"))
            throw new WorkspaceError(415, "Upload a UTF-8 .txt, .md or text-based .pdf file.");
        return name;
    }

    public static async Task<List<Passage>> ExtractAsync(string name, byte[] bytes, CancellationToken ct)
    {
        string text;
        if (Path.GetExtension(name).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            await ParserSlot.WaitAsync(ct);
            try { text = await ExtractPdfAsync(bytes, ct); }
            finally { ParserSlot.Release(); }
        }
        else
        {
            try { text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
            catch (DecoderFallbackException) { throw new WorkspaceError(422, "Text files must use UTF-8."); }
        }
        if (text.Length > MaxText) throw new WorkspaceError(413, "A document can contain up to 120,000 text characters.");
        if (text.Contains('\0')) throw new WorkspaceError(422, "The document contains binary data.");

        var pages = (text.EndsWith('\f') ? text[..^1] : text).Split('\f');
        if (pages.Length > 100) throw new WorkspaceError(413, "A document can contain up to 100 pages.");
        var passages = new List<Passage>();
        for (var page = 0; page < pages.Length; page++)
        {
            var body = Whitespace().Replace(pages[page], " ").Trim();
            for (var start = 0; start < body.Length;)
            {
                var end = Math.Min(body.Length, start + PassageSize);
                if (end < body.Length)
                {
                    var space = body.LastIndexOf(' ', end, PassageSize / 2);
                    if (space > start) end = space;
                    if (char.IsHighSurrogate(body[end - 1])) end--;
                }
                passages.Add(new(page + 1, passages.Count + 1, body[start..end]));
                if (end == body.Length) break;
                start = end - 100;
                if (char.IsLowSurrogate(body[start])) start++;
            }
        }
        if (passages.Count == 0) throw new WorkspaceError(422, "No selectable text was found. Apply OCR to scanned pages before uploading.");
        return passages;
    }

    private static async Task<string> ExtractPdfAsync(byte[] bytes, CancellationToken ct)
    {
        var dir = Directory.CreateTempSubdirectory("workspace-pdf-");
        try
        {
            var input = Path.Combine(dir.FullName, "source.pdf");
            var output = Path.Combine(dir.FullName, "pages.txt");
            await File.WriteAllBytesAsync(input, bytes, ct);
            // Bound native parser resources even for compressed or malformed input.
            var start = new ProcessStartInfo("prlimit") { UseShellExecute = false, RedirectStandardError = true };
            start.Environment.Clear();
            start.Environment["PATH"] = "/usr/bin:/bin";
            foreach (var arg in new[] { "--as=268435456", "--cpu=6", "--fsize=524288", "--", "pdftotext",
                "-enc", "UTF-8", "-l", "101", input, output })
                start.ArgumentList.Add(arg);
            using var parser = Process.Start(start) ?? throw new InvalidOperationException("PDF parser could not start.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            var drain = parser.StandardError.BaseStream.CopyToAsync(Stream.Null);
            try { await parser.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException)
            {
                if (!parser.HasExited) parser.Kill(entireProcessTree: true);
                await parser.WaitForExitAsync();
                ct.ThrowIfCancellationRequested();
                throw new WorkspaceError(422, "The PDF exceeded the parsing time limit.");
            }
            await drain;
            if (parser.ExitCode != 0) throw new WorkspaceError(422, "The PDF is unreadable, encrypted or exceeds parser limits.");
            return await File.ReadAllTextAsync(output, ct);
        }
        finally { dir.Delete(recursive: true); }
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
