using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace DauThau;

public sealed class PdfExtractor(SourceClient source, IConfiguration config)
{
    public async Task<List<PageText>> Extract(Tender tender, CancellationToken ct)
    {
        var pages = new List<PageText>();
        foreach (var attachment in tender.Attachments)
        {
            var extension = Path.GetExtension(attachment.Name).ToLowerInvariant();
            if (extension is ".doc" or ".docx" or ".xls" or ".xlsx" or ".zip" or ".rar" or ".7z") continue;
            var bytes = await source.AttachmentBytes(attachment, config.GetValue("Pdf:MaxBytes", 30 * 1024 * 1024), ct);
            if (!bytes.AsSpan().StartsWith("%PDF-"u8))
                throw new InvalidDataException($"Tệp {attachment.Name} không phải PDF.");
            var directory = Directory.CreateTempSubdirectory("dauthau-pdf-");
            try
            {
                var input = Path.Combine(directory.FullName, "source.pdf");
                await File.WriteAllBytesAsync(input, bytes, ct);
                var maxPages = config.GetValue("Pdf:MaxPages", 300);
                var text = await Run("TextTool", "pdftotext", ["-layout", "-enc", "UTF-8", "-l", (maxPages + 1).ToString(), input, "-"], ct);
                var chunks = text.Split('\f');
                var pageCount = chunks.Length - (chunks[^1].Length == 0 ? 1 : 0);
                if (pageCount == 0 || pageCount > maxPages)
                    throw new InvalidDataException($"Tệp {attachment.Name} có số trang ngoài giới hạn 1–{maxPages}.");
                var attachmentKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(attachment.Url)));

                for (var index = 0; index < pageCount; index++)
                {
                    var page = index + 1;
                    var content = chunks[index];
                    var method = "TEXT";
                    if (content.Count(char.IsLetterOrDigit) < config.GetValue("Pdf:MinTextCharacters", 35))
                    {
                        var image = Path.Combine(directory.FullName, "page");
                        await Run("RenderTool", "pdftoppm", ["-f", page.ToString(), "-l", page.ToString(), "-scale-to", "2800",
                            "-singlefile", "-png", input, image], ct);
                        var ocr = await Run("OcrTool", "tesseract", [image + ".png", "stdout", "-l", config["Pdf:Language"] ?? "vie+eng"], ct);
                        if (!string.IsNullOrWhiteSpace(ocr))
                        {
                            content = string.IsNullOrWhiteSpace(content) ? ocr : content + "\n\n" + ocr;
                            method = "OCR";
                        }
                    }

                    pages.Add(new(attachmentKey, attachment.Name, page, method, content.Trim()));
                }
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }
        return pages;
    }

    async Task<string> Run(string key, string fallback, string[] arguments, CancellationToken ct)
    {
        var start = new ProcessStartInfo(config["Pdf:" + key] ?? fallback)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException($"Không thể chạy {fallback}.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0)
            {
                var message = (await error).Trim();
                throw new InvalidDataException($"{fallback}: {message[..Math.Min(500, message.Length)]}");
            }
            return await output;
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException($"{fallback} quá thời gian xử lý.");
        }
    }
}

