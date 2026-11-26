using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using ITNavet.Core.Common;
using ITNavet.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ITNavet.Infrastructure.Work;

public sealed class AttachmentOptions
{
    public const string Section = "Attachments";

    /// <summary>Katalog för godkända filer. Utanför webbroten, läs/skriv endast för appkontot.</summary>
    public string StoragePath { get; set; } = "";

    /// <summary>Karantän för nya filer innan skanning.</summary>
    public string QuarantinePath { get; set; } = "";

    public long MaxBytes { get; set; } = 25L * 1024 * 1024;

    /// <summary>Required: filer publiceras först efter godkänd skanning. Disabled: ingen skanning (endast utveckling eller dokumenterat beslut).</summary>
    public string ScanMode { get; set; } = "Required";

    public string ClamdHost { get; set; } = "127.0.0.1";

    public int ClamdPort { get; set; } = 3310;

    public int ClamdTimeoutSeconds { get; set; } = 30;
}

public enum ScanVerdict
{
    Clean,
    Infected,
    Unavailable,
}

public sealed record ScanResult(ScanVerdict Verdict, string Detail);

/// <summary>Skanneradapter. Standard är ClamAV (clamd) lokalt med offline-uppdaterade signaturer.</summary>
public interface IAttachmentScanner
{
    Task<ScanResult> ScanAsync(string path, CancellationToken ct);
}

/// <summary>clamd INSTREAM-protokollet över TCP. Fel eller tidsgräns ger Unavailable, aldrig Clean.</summary>
public sealed class ClamdScanner(IOptions<AttachmentOptions> options, ILogger<ClamdScanner> logger) : IAttachmentScanner
{
    public async Task<ScanResult> ScanAsync(string path, CancellationToken ct)
    {
        var o = options.Value;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(o.ClamdTimeoutSeconds));
            using var client = new TcpClient();
            await client.ConnectAsync(o.ClamdHost, o.ClamdPort, timeout.Token);
            await using var stream = client.GetStream();
            await stream.WriteAsync("zINSTREAM\0"u8.ToArray(), timeout.Token);
            await using (var file = File.OpenRead(path))
            {
                var buffer = new byte[64 * 1024];
                var header = new byte[4];
                int read;
                while ((read = await file.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(header, (uint)read);
                    await stream.WriteAsync(header, timeout.Token);
                    await stream.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                }
            }

            await stream.WriteAsync(new byte[4], timeout.Token);
            using var reader = new StreamReader(stream, Encoding.ASCII);
            var reply = (await reader.ReadToEndAsync(timeout.Token)).TrimEnd('\0', '\n');
            if (reply.EndsWith("OK", StringComparison.Ordinal))
            {
                return new ScanResult(ScanVerdict.Clean, "clamd: OK");
            }

            return reply.EndsWith("FOUND", StringComparison.Ordinal)
                ? new ScanResult(ScanVerdict.Infected, reply.Length > 200 ? reply[..200] : reply)
                : new ScanResult(ScanVerdict.Unavailable, "clamd: oväntat svar");
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
        {
            logger.LogWarning(ex, "Skannern svarar inte");
            return new ScanResult(ScanVerdict.Unavailable, "Skannern svarar inte");
        }
    }
}

public sealed record AttachmentView(
    Guid Id, Guid ResourceId, string OriginalName, string ContentType, long SizeBytes, string Sha256, string Status, string? ScanResult,
    string UploadedBy, string? UploaderName, DateTime CreatedAt);

/// <summary>
/// Bilagor. Filer streamas till karantän med storleksgräns och hash, kontrolleras mot en
/// vitlista av filformat (ändelse + filsignatur), skannas och flyttas först därefter till lagringen.
/// Uppladdat innehåll körs aldrig och visas aldrig inline.
/// </summary>
public sealed class AttachmentService
{
    private sealed record FileType(string ContentType, Func<byte[], bool> Signature);

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] Zip = [0x50, 0x4B, 0x03, 0x04];

    private static readonly Dictionary<string, FileType> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = new("application/pdf", h => StartsWith(h, "%PDF-"u8.ToArray())),
        [".png"] = new("image/png", h => StartsWith(h, Png)),
        [".jpg"] = new("image/jpeg", h => StartsWith(h, [0xFF, 0xD8, 0xFF])),
        [".jpeg"] = new("image/jpeg", h => StartsWith(h, [0xFF, 0xD8, 0xFF])),
        [".txt"] = new("text/plain", IsPlainText),
        [".csv"] = new("text/csv", IsPlainText),
        [".docx"] = new("application/vnd.openxmlformats-officedocument.wordprocessingml.document", h => StartsWith(h, Zip)),
        [".xlsx"] = new("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", h => StartsWith(h, Zip)),
        [".pptx"] = new("application/vnd.openxmlformats-officedocument.presentationml.presentation", h => StartsWith(h, Zip)),
        [".odt"] = new("application/vnd.oasis.opendocument.text", h => StartsWith(h, Zip)),
        [".ods"] = new("application/vnd.oasis.opendocument.spreadsheet", h => StartsWith(h, Zip)),
    };

    private readonly IDbConnectionFactory _db;
    private readonly IAttachmentScanner _scanner;
    private readonly AttachmentOptions _options;
    private readonly JobQueue _jobs;
    private readonly TimeProvider _time;

    public AttachmentService(IDbConnectionFactory db, IAttachmentScanner scanner, IOptions<AttachmentOptions> options, JobQueue jobs, TimeProvider time)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
        _scanner = scanner;
        _options = options.Value;
        _jobs = jobs;
        _time = time;
    }

    public static IReadOnlyCollection<string> AllowedExtensions => Allowed.Keys;

    private const string Columns =
        """
        a.id AS Id, a.resource_id AS ResourceId, a.original_name AS OriginalName, a.content_type AS ContentType, a.size_bytes AS SizeBytes,
        a.sha256 AS Sha256, a.status AS Status, a.scan_result AS ScanResult, a.uploaded_by AS UploadedBy, u.display_name AS UploaderName, a.created_at AS CreatedAt
        """;

    public async Task<IReadOnlyList<AttachmentView>> ListAsync(Guid resourceId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return (await c.QueryAsync<AttachmentView>(
            $"SELECT {Columns} FROM core_attachment a LEFT JOIN core_user u ON CONCAT('user:', u.id) = a.uploaded_by WHERE a.resource_id = @resourceId AND a.deleted_at IS NULL ORDER BY a.created_at",
            new { resourceId })).ToList();
    }

    public async Task<AttachmentView> UploadAsync(Guid resourceId, string fileName, Stream content, string actor, CancellationToken ct)
    {
        var name = SanitizeFileName(fileName);
        var extension = Path.GetExtension(name);
        if (!Allowed.TryGetValue(extension, out var type))
        {
            throw ValidationException.For("file", $"Filtypen är inte tillåten. Tillåtna: {string.Join(", ", Allowed.Keys)}.");
        }

        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        Directory.CreateDirectory(_options.QuarantinePath);
        var quarantine = Path.Combine(_options.QuarantinePath, key);
        long size = 0;
        string sha;
        var header = new byte[512];
        var headerLength = 0;
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var target = new FileStream(quarantine, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, ct)) > 0)
                {
                    size += read;
                    if (size > _options.MaxBytes)
                    {
                        throw ValidationException.For("file", $"Filen är större än {_options.MaxBytes / 1024 / 1024} MiB.");
                    }

                    if (headerLength < header.Length)
                    {
                        var n = Math.Min(read, header.Length - headerLength);
                        Array.Copy(buffer, 0, header, headerLength, n);
                        headerLength += n;
                    }

                    hash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }

            sha = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (size == 0)
            {
                throw ValidationException.For("file", "Filen är tom.");
            }

            if (!type.Signature(header[..headerLength]))
            {
                throw ValidationException.For("file", "Filens innehåll stämmer inte med filtypen.");
            }
        }
        catch
        {
            File.Delete(quarantine);
            throw;
        }

        var id = Guid.NewGuid();
        var now = _time.GetUtcNow().UtcDateTime;
        await using (var c = await _db.OpenAsync(ct))
        {
            await c.ExecuteAsync(
                """
                INSERT INTO core_attachment (id, resource_id, storage_key, original_name, content_type, size_bytes, sha256, status, uploaded_by, created_at)
                VALUES (@id, @resourceId, @key, @name, @contentType, @size, @sha, 'pending_scan', @actor, @now)
                """,
                new { id, resourceId, key, name, contentType = type.ContentType, size, sha, actor, now });
        }

        await ScanAsync(id, ct);
        return (await GetAsync(resourceId, id, ct))!;
    }

    /// <summary>
    /// Skannar en fil i karantän. Ren fil flyttas till lagringen och blir tillgänglig; smittad tas bort.
    /// Är skannern otillgänglig ligger filen kvar som väntande och ett jobb försöker igen.
    /// </summary>
    public async Task<ScanVerdict> ScanAsync(Guid attachmentId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        var row = await c.QuerySingleOrDefaultAsync<(string Key, string Status)?>(
            "SELECT storage_key, status FROM core_attachment WHERE id = @attachmentId", new { attachmentId });
        if (row is null || row.Value.Status != "pending_scan")
        {
            return ScanVerdict.Clean;
        }

        var quarantine = Path.Combine(_options.QuarantinePath, row.Value.Key);
        var result = string.Equals(_options.ScanMode, "Disabled", StringComparison.OrdinalIgnoreCase)
            ? new ScanResult(ScanVerdict.Clean, "Skanning avstängd i konfigurationen")
            : await _scanner.ScanAsync(quarantine, ct);
        var now = _time.GetUtcNow().UtcDateTime;
        switch (result.Verdict)
        {
            case ScanVerdict.Clean:
                var target = StoragePath(row.Value.Key);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(quarantine, target, overwrite: false);
                await c.ExecuteAsync(
                    "UPDATE core_attachment SET status = 'available', scan_result = @detail, scanned_at = @now WHERE id = @attachmentId",
                    new { attachmentId, detail = result.Detail, now });
                break;
            case ScanVerdict.Infected:
                File.Delete(quarantine);
                await c.ExecuteAsync(
                    "UPDATE core_attachment SET status = 'infected', scan_result = @detail, scanned_at = @now WHERE id = @attachmentId",
                    new { attachmentId, detail = result.Detail, now });
                break;
            default:
                await c.ExecuteAsync("UPDATE core_attachment SET scan_result = @detail WHERE id = @attachmentId", new { attachmentId, detail = result.Detail });
                await _jobs.EnqueueAsync(new JobRequest("core.attachments.scan", "core", new { attachmentId }, IdempotencyKey: $"scan:{attachmentId}",
                    RunAfter: now.AddMinutes(1)), ct);
                break;
        }

        return result.Verdict;
    }

    public async Task<IReadOnlyList<Guid>> PendingAsync(CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return (await c.QueryAsync<Guid>("SELECT id FROM core_attachment WHERE status = 'pending_scan' AND deleted_at IS NULL LIMIT 200")).ToList();
    }

    /// <summary>Bilagan måste höra till just den resursen. Ett fristående fil-ID ger ingenting.</summary>
    public async Task<AttachmentView?> GetAsync(Guid resourceId, Guid attachmentId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<AttachmentView>(
            $"SELECT {Columns} FROM core_attachment a LEFT JOIN core_user u ON CONCAT('user:', u.id) = a.uploaded_by WHERE a.id = @attachmentId AND a.resource_id = @resourceId AND a.deleted_at IS NULL",
            new { attachmentId, resourceId });
    }

    public async Task<(AttachmentView View, string Path)?> OpenAsync(Guid resourceId, Guid attachmentId, CancellationToken ct)
    {
        var view = await GetAsync(resourceId, attachmentId, ct);
        if (view is null || view.Status != "available")
        {
            return null;
        }

        await using var c = await _db.OpenAsync(ct);
        var key = await c.ExecuteScalarAsync<string>("SELECT storage_key FROM core_attachment WHERE id = @attachmentId", new { attachmentId });
        var path = StoragePath(key!);
        return File.Exists(path) ? (view, path) : null;
    }

    public async Task DeleteAsync(Guid resourceId, Guid attachmentId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        if (await c.ExecuteAsync("UPDATE core_attachment SET deleted_at = @now WHERE id = @attachmentId AND resource_id = @resourceId AND deleted_at IS NULL",
                new { attachmentId, resourceId, now = _time.GetUtcNow().UtcDateTime }) == 0)
        {
            throw new NotFoundException();
        }
    }

    private string StoragePath(string key) => Path.Combine(_options.StoragePath, key[..2], key[2..4], key);

    /// <summary>Bara filnamnet behålls; sökvägar, styrtecken och reserverade tecken tas bort.</summary>
    public static string SanitizeFileName(string fileName)
    {
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        var clean = new string(name.Where(ch => !char.IsControl(ch) && ch is not ('"' or '<' or '>' or '|' or ':' or '*' or '?' or '/')).ToArray()).Trim(' ', '.');
        if (clean.Length == 0)
        {
            throw ValidationException.For("file", "Ogiltigt filnamn.");
        }

        return clean.Length > 200 ? clean[..150] + Path.GetExtension(clean) : clean;
    }

    private static bool StartsWith(byte[] header, byte[] prefix) => header.Length >= prefix.Length && header.AsSpan(0, prefix.Length).SequenceEqual(prefix);

    private static bool IsPlainText(byte[] header)
    {
        if (header.Contains((byte)0))
        {
            return false;
        }

        try
        {
            _ = new UTF8Encoding(false, true).GetString(header.AsSpan(0, Utf8Boundary(header)));
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static int Utf8Boundary(byte[] h)
    {
        // Klipp inte mitt i ett flerbytestecken i slutet av den inlästa delen.
        var end = h.Length;
        for (var i = Math.Max(0, end - 3); i < end; i++)
        {
            if ((h[i] & 0xC0) == 0xC0)
            {
                return i;
            }
        }

        return end;
    }
}
