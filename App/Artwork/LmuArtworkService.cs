using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using LMUPowerPack.Lmu;
using LMUPowerPack.Persistence;

namespace LMUPowerPack.Artwork;

public sealed record ArtworkImportResult(int Imported, int Unchanged, long Bytes);
public sealed record LayoutCacheResult(string? DataUri, string? Error = null);

/// <summary>Player-local artwork only. Nothing is written to wwwroot or the game installation.</summary>
public sealed class LmuArtworkService(LmuSettingsStore settings, LmuRestClient rest)
{
    private const int MaxImageBytes = 8 * 1024 * 1024;
    private readonly SemaphoreSlim importLock = new(1, 1);
    private readonly SemaphoreSlim layoutLock = new(1, 1);
    private readonly ConcurrentDictionary<string, string> images = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> retryAfter = new();
    public string DirectoryPath { get; } = Path.Combine(settings.DirectoryPath, "artwork");
    public event EventHandler? Changed;

    // A dismissed prompt or a partially written cache is not a completed import. Reuse the
    // manifest written by earlier versions, so existing players do not repeat onboarding.
    public bool HasCompletedImport
    {
        get
        {
            try
            {
                using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(DirectoryPath, "manifest.json")));
                var root = manifest.RootElement;
                return root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("schemaVersion", out var schema) && schema.ValueKind == JsonValueKind.Number && schema.TryGetInt32(out var version) && version == 1
                    && root.TryGetProperty("importedAt", out var date) && date.ValueKind == JsonValueKind.String && date.TryGetDateTimeOffset(out _)
                    && root.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array && entries.GetArrayLength() > 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return false; }
        }
    }

    public string? FindInstallDirectory(string? preferred = null)
    {
        if (HasUiZip(preferred)) return Path.GetFullPath(preferred!);
        if (HasUiZip(settings.CurrentInstallDirectory)) return settings.CurrentInstallDirectory;
        var steamRoots = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam"),
            @"C:\Steam"
        };
        if (OperatingSystem.IsWindows())
        {
            if (Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) is string root)
                steamRoots.Insert(0, root);
        }
        foreach (var steam in steamRoots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray())
        {
            var libraries = new List<string> { steam };
            var libraryFile = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            if (File.Exists(libraryFile))
                libraries.AddRange(Regex.Matches(File.ReadAllText(libraryFile), "\"path\"\\s*\"([^\"]+)\"")
                    .Select(match => match.Groups[1].Value.Replace("\\\\", "\\")));
            foreach (var library in libraries.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var manifest = Path.Combine(library, "steamapps", "appmanifest_2399420.acf");
                if (!File.Exists(manifest)) continue;
                var match = Regex.Match(File.ReadAllText(manifest), "\"installdir\"\\s*\"([^\"]+)\"");
                if (!match.Success) continue;
                var install = Path.Combine(library, "steamapps", "common", match.Groups[1].Value);
                if (HasUiZip(install)) return install;
            }
        }
        return null;
    }

    private static bool HasUiZip(string? directory) => !string.IsNullOrWhiteSpace(directory)
        && File.Exists(Path.Combine(directory, "Bin", "UI.zip"));

    // Flatten only explicitly approved leaf names, never trust archive paths as output paths.
    public static string? ImportRelativePath(string entryName)
    {
        var path = entryName.Replace('\\', '/');
        var parts = path.Split('/');
        if (parts.Any(p => p is ".." or "." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) return null;
        var allowed = new (string Prefix, string Output, string[] Extensions)[]
        {
            ("start/images/tracks/logos/", "logos", [".svg"]),
            ("start/images/cars/FrontThumbnail/", "cars", [".webp"])
        };
        foreach (var rule in allowed)
        {
            if (!path.StartsWith(rule.Prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var leaf = path[rule.Prefix.Length..];
            if (leaf.Length == 0 || leaf.Contains('/') || !rule.Extensions.Contains(Path.GetExtension(leaf), StringComparer.OrdinalIgnoreCase)) return null;
            return Path.Combine(rule.Output, leaf);
        }
        return null;
    }

    public async Task<ArtworkImportResult> ImportAsync(string installDirectory,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        await importLock.WaitAsync(ct);
        try
        {
            // ZIP contains Windows-style separators; ZipArchive reads them without extracting paths.
            using var archive = ZipFile.OpenRead(Path.Combine(installDirectory, "Bin", "UI.zip"));
            var selected = archive.Entries.Select(e => (Entry: e, Relative: ImportRelativePath(e.FullName)))
                .Where(e => e.Relative is not null).ToArray();
            if (selected.Length == 0 || selected.Length > 5000) throw new InvalidDataException("No supported artwork found, or too many entries.");
            long bytes = 0;
            var imported = 0;
            var unchanged = 0;
            foreach (var (entry, relative) in selected)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Length is <= 0 or > MaxImageBytes || bytes + entry.Length > 256L * 1024 * 1024)
                    throw new InvalidDataException("Artwork exceeds the import size limit.");
                using var source = entry.Open();
                using var buffer = new MemoryStream();
                // Read with an actual byte limit as well as checking the archive's declared length.
                var chunk = new byte[65536];
                int read;
                while ((read = await source.ReadAsync(chunk, ct)) > 0)
                {
                    if (buffer.Length + read > MaxImageBytes) throw new InvalidDataException("Artwork entry is too large.");
                    await buffer.WriteAsync(chunk.AsMemory(0, read), ct);
                }
                var data = buffer.ToArray();
                if (string.Equals(Path.GetExtension(relative), ".svg", StringComparison.OrdinalIgnoreCase)) data = NormalizeSvg(data);
                bytes += data.Length;
                var destination = Path.Combine(DirectoryPath, relative!);
                if (File.Exists(destination) && (await File.ReadAllBytesAsync(destination, ct)).AsSpan().SequenceEqual(data)) unchanged++;
                else
                {
                    await WriteAtomicAsync(destination, data, ct);
                    images.TryRemove(destination, out _);
                    imported++;
                }
                progress?.Report($"{imported + unchanged} / {selected.Length}");
            }
            var manifest = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 1, importedAt = DateTimeOffset.UtcNow,
                source = Path.GetFullPath(installDirectory), sourceZipLastWriteUtc = File.GetLastWriteTimeUtc(Path.Combine(installDirectory, "Bin", "UI.zip")),
                entries = selected.Select(e => e.Relative), bytes
            });
            await WriteAtomicAsync(Path.Combine(DirectoryPath, "manifest.json"), manifest, ct);
            Changed?.Invoke(this, EventArgs.Empty);
            return new(imported, unchanged, bytes);
        }
        finally { importLock.Release(); }
    }

    public string? CarImage(LmuAsset? car)
    {
        if (car is null) return null;
        var file = car.VehicleFile?.Replace('\\', '/').Split('/').LastOrDefault();
        var stem = string.IsNullOrWhiteSpace(file) ? car.Id : Path.GetFileNameWithoutExtension(file);
        return Image(Path.Combine("cars", stem + "_frontAngle.webp"));
    }

    public string? TrackLogo(LmuAsset? track, string? name = null) => TrackImage(track, name, "logos", ".svg");
    public string? TrackCard(LmuAsset? track, string? name = null) => TrackImage(track, name, "cards", ".webp");

    private string? TrackImage(LmuAsset? track, string? name, string folder, string extension)
    {
        // Prefer native scene description. Names are only a presentation fallback when LMU is offline.
        var key = TrackKey(string.IsNullOrWhiteSpace(track?.SceneDesc) ? name ?? track?.Name ?? "" : track.SceneDesc);
        return key is null ? null : Image(Path.Combine(folder, key + extension));
    }

    public static string? TrackKey(string scene)
    {
        var keys = new (string Match, string File)[]
        {
            ("bahrain", "bahrainwec"), ("cota", "cotawec"), ("fuji", "fujiwec"),
            ("imola", "imolawec"), ("interlagos", "interlagoswec"), ("lemans", "lemanswec"),
            ("le mans", "lemanswec"), ("monza", "monzawec"), ("portimao", "portimaowec"),
            ("qatar", "qatarwec"), ("lusail", "qatarwec"), ("sebring", "sebringwec"), ("spa", "spawec"),
            ("silverstone", "silverstoneelms"), ("paulricard", "paulricardelms"), ("paul ricard", "paulricardelms"),
            ("barcelona", "barcelonaelms"), ("daytona", "daytona"), ("lagunaseca", "lagunaseca"),
            ("laguna seca", "lagunaseca"), ("roadatlanta", "roadatlanta"), ("road atlanta", "roadatlanta"), ("longbeach", "longbeach"), ("long beach", "longbeach")
        };
        foreach (var key in keys)
            if (scene.Contains(key.Match, StringComparison.OrdinalIgnoreCase)) return key.File;
        return null;
    }

    public string LayoutPath(string trackId) => Path.Combine(DirectoryPath, "layouts", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(trackId))) + "-v2.svg");

    public async Task<LayoutCacheResult> GetLayoutAsync(string trackId, bool canConnect, CancellationToken ct = default,
        string? sceneDesc = null, bool forMap = false)
    {
        if (string.IsNullOrWhiteSpace(trackId)) return new(null);
        var path = LayoutPath(trackId);
        // File existence, not connection state or an in-memory flag, is authoritative.
        var cached = ImageFile(path, forMap);
        if (cached is not null) return new(cached);
        if (!canConnect) return new(null);
        await layoutLock.WaitAsync(ct);
        try
        {
            cached = ImageFile(path, forMap);
            if (cached is not null) return new(cached);
            if (retryAfter.TryGetValue(trackId, out var retry) && retry > DateTimeOffset.UtcNow) return new(null);
            var response = await rest.GetAsync($"/rest/race/track/{Uri.EscapeDataString(trackId)}/trackmap", ct);
            if (!response.IsSuccess) throw new InvalidDataException($"LMU track map: HTTP {response.StatusCode}.");
            var svg = BuildLayoutSvg(response.Json(), sceneDesc ?? trackId);
            await WriteAtomicAsync(path, Encoding.UTF8.GetBytes(svg), ct);
            retryAfter.TryRemove(trackId, out _);
            Changed?.Invoke(this, EventArgs.Empty);
            return new(ImageFile(path, forMap));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            retryAfter[trackId] = DateTimeOffset.UtcNow.AddSeconds(30);
            return new(null, ex.Message);
        }
        finally { layoutLock.Release(); }
    }

    // Match LMU's track presentation rather than displaying raw world-coordinate orientation.
    private static double TrackMapRotation(string sceneDesc)
    {
        var scene = sceneDesc.Replace(" ", "").ToLowerInvariant();
        var rotations = new (string Track, double Degrees)[]
        {
            ("bahrain", 177.6), ("fuji", 307), ("lemans", 180), ("monza", 175),
            ("portimao", 196.3), ("sebring", 269.5), ("spa", 180), ("imola", 90),
            ("cota", -85), ("qatar", -151.3), ("paulricard", -104), ("barcelona", -32.9),
            ("daytona", 144), ("laguna", 156), ("longbeach", -92), ("roadatlanta", 155)
        };
        foreach (var (track, degrees) in rotations)
            if (scene.Contains(track, StringComparison.Ordinal)) return degrees;
        return 0;
    }

    public static string BuildLayoutSvg(JsonNode? json, string sceneDesc = "")
    {
        if (json is not JsonArray array || array.Count > 100000) throw new InvalidDataException("Invalid track map array.");
        var points = new List<(double X, double Y, int Type)>();
        foreach (var node in array)
        {
            if (node?["type"] is not JsonValue type || !type.TryGetValue<int>(out var kind) || kind is not (0 or 1)) continue;
            if (node["x"] is not JsonValue x || !x.TryGetValue<double>(out var yValue)
                || node["z"] is not JsonValue z || !z.TryGetValue<double>(out var xValue)
                || !double.IsFinite(xValue) || !double.IsFinite(yValue)) throw new InvalidDataException("Invalid track coordinates.");
            points.Add((xValue, yValue, kind));
        }
        if (points.Count < 3) throw new InvalidDataException("Track map has too few points.");
        var angle = TrackMapRotation(sceneDesc) * Math.PI / 180;
        if (angle != 0)
        {
            var centerX = (points.Min(p => p.X) + points.Max(p => p.X)) / 2;
            var centerY = (points.Min(p => p.Y) + points.Max(p => p.Y)) / 2;
            var cos = Math.Cos(angle); var sin = Math.Sin(angle);
            points = points.Select(p => (
                X: centerX + cos * (p.X - centerX) - sin * (p.Y - centerY),
                Y: centerY + sin * (p.X - centerX) + cos * (p.Y - centerY),
                p.Type)).ToList();
        }
        var track = points.Where(p => p.Type == 0).ToArray();
        if (track.Length < 3) throw new InvalidDataException("Track map has too few points.");
        var minX = points.Min(p => p.X); var minY = points.Min(p => p.Y);
        var width = points.Max(p => p.X) - minX; var height = points.Max(p => p.Y) - minY;
        if (width <= 0 || height <= 0) throw new InvalidDataException("Track map has no area.");
        var size = Math.Max(width, height); var padding = size * .06;
        static string N(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
        string PathData(int kind)
        {
            var path = new StringBuilder();
            (double X, double Y, int Type)? previous = null;
            foreach (var point in points.Where(p => p.Type == kind))
            {
                var jump = previous is { } p && Math.Sqrt(Math.Pow(point.X - p.X, 2) + Math.Pow(point.Y - p.Y, 2)) > 28;
                path.Append(previous is null || jump ? 'M' : 'L').Append(N(point.X)).Append(',').Append(N(point.Y));
                previous = point;
            }
            // Close only if the last point actually meets the first; never bridge a large missing section.
            if (kind == 0 && Math.Sqrt(Math.Pow(track[0].X - track[^1].X, 2) + Math.Pow(track[0].Y - track[^1].Y, 2)) <= 28) path.Append('Z');
            return path.ToString();
        }
        return $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"{N(minX - padding)} {N(minY - padding)} {N(width + padding * 2)} {N(height + padding * 2)}\"><g fill=\"none\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path stroke=\"#77838e\" stroke-width=\"{N(size * .003)}\" d=\"{PathData(1)}\"/><path stroke=\"#eef3f6\" stroke-width=\"{N(size * .007)}\" d=\"{PathData(0)}\"/></g></svg>";
    }

    private string? Image(string relative)
    {
        var full = Path.GetFullPath(Path.Combine(DirectoryPath, relative));
        if (!full.StartsWith(Path.GetFullPath(DirectoryPath) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
        return ImageFile(full);
    }

    private string? ImageFile(string path, bool mapLayout = false)
    {
        var cacheKey = mapLayout ? path + "#map" : path;
        try
        {
            if (!File.Exists(path))
            {
                images.TryRemove(path, out _);
                images.TryRemove(path + "#map", out _);
                return null;
            }
            if (images.TryGetValue(cacheKey, out var uri)) return uri;
            var info = new FileInfo(path);
            if (info.Length is <= 0 or > MaxImageBytes) return null;
            var bytes = File.ReadAllBytes(path);
            var mime = Path.GetExtension(path).ToLowerInvariant() switch { ".svg" => "image/svg+xml", ".webp" => "image/webp", ".png" => "image/png", _ => null };
            if (mime is null) return null;
            if (mime == "image/svg+xml") bytes = NormalizeSvg(bytes, mapLayout);
            uri = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
            // Bound decoded image references; files on disk remain the long-lived cache.
            if (images.Count > 64) images.Clear();
            images[cacheKey] = uri;
            return uri;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or InvalidDataException) { return null; }
    }

    private static byte[] NormalizeSvg(byte[] bytes, bool mapLayout = false)
    {
        // One shipped logo uses xlink:href without declaring xlink. Supply only that known
        // namespace in parser context; serialization adds the required declarations locally.
        var names = new NameTable();
        var namespaces = new XmlNamespaceManager(names);
        namespaces.AddNamespace("xlink", "http://www.w3.org/1999/xlink");
        using var reader = XmlReader.Create(new MemoryStream(bytes),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxImageBytes },
            new XmlParserContext(names, namespaces, null, XmlSpace.None));
        var document = XDocument.Load(reader);
        if (document.Root?.Name.LocalName != "svg") throw new InvalidDataException("Not an SVG image.");
        if (document.Root.Name.NamespaceName.Length == 0)
        {
            XNamespace svg = "http://www.w3.org/2000/svg";
            foreach (var element in document.Root.DescendantsAndSelf().Where(e => e.Name.NamespaceName.Length == 0))
                element.Name = svg + element.Name.LocalName;
        }
        foreach (var element in document.Descendants())
        {
            if (element.Name.LocalName is "script" or "foreignObject") throw new InvalidDataException("Active SVG content is not allowed.");
            foreach (var attribute in element.Attributes())
            {
                if (attribute.Name.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase)
                    || attribute.Name.LocalName == "href" && !attribute.Value.StartsWith('#') && !IsEmbeddedPng(attribute.Value)) throw new InvalidDataException("External SVG content is not allowed.");
            }
            foreach (var value in element.Attributes().Select(a => a.Value).Append(element.Name.LocalName == "style" ? element.Value : ""))
            {
                if (value.Contains("@import", StringComparison.OrdinalIgnoreCase)
                    || Regex.Matches(value, @"url\(([^)]*)\)", RegexOptions.IgnoreCase)
                        .Any(m => !m.Groups[1].Value.Trim().Trim('\'', '"').StartsWith('#')))
                    throw new InvalidDataException("External SVG styles are not allowed.");
            }
        }
        if (mapLayout)
        {
            // Map round cards show the layout at small sizes, down to a 32px mask when zoomed out.
            foreach (var path in document.Descendants(document.Root.Name.Namespace + "path"))
                if (path.Attribute("stroke-width") is { } width
                    && double.TryParse(width.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                    width.Value = (value * 5).ToString("0.###", CultureInfo.InvariantCulture);
        }
        return Encoding.UTF8.GetBytes(document.ToString(SaveOptions.DisableFormatting));
    }

    private static bool IsEmbeddedPng(string value)
    {
        const string prefix = "data:image/png;base64,";
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || value.Length > MaxImageBytes) return false;
        try
        {
            var bytes = Convert.FromBase64String(value[prefix.Length..]);
            return bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        }
        catch (FormatException) { return false; }
    }

    private static async Task WriteAtomicAsync(string path, byte[] data, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, data, ct);
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
