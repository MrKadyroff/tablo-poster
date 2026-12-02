using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LedImageUpdaterService.UI;

/// <summary>
/// Keeps the list of points in step with the rates API: every working exchange office the API
/// returns that is not in layout/points/index.json yet is registered automatically — index entry,
/// config/points/{id}.json and layout/points/{id}.compose.json (copied from an existing point,
/// currencies taken automatically, laid out on first open). Mobile app / website rate sheets,
/// archived and switched-off offices are skipped.
/// </summary>
internal static class PointRegistry
{
    private static string AppDir => AppContext.BaseDirectory;
    private static string IndexPath => Path.Combine(AppDir, "layout", "points", "index.json");

    private static readonly JsonSerializerOptions ReadOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonDocumentOptions DocOpts = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,   // keep Cyrillic readable in the files
    };

    /// <summary>Adds the API's new points. Returns the ids that were added (empty when nothing changed or the API is down).</summary>
    public static async Task<List<string>> SyncFromApiAsync(string apiUrl, CancellationToken ct = default)
    {
        List<DeptDto>? depts;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            await using var stream = await http.GetStreamAsync(apiUrl, ct);
            depts = await JsonSerializer.DeserializeAsync<List<DeptDto>>(stream, ReadOpts, ct);
        }
        catch { return []; }
        if (depts is null || depts.Count == 0) return [];

        try { return AddMissing(depts); }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[Points] автодобавление точек не удалось: {ex.Message}");
            return [];
        }
    }

    private static List<string> AddMissing(List<DeptDto> depts)
    {
        JsonObject root;
        if (File.Exists(IndexPath))
            root = JsonNode.Parse(File.ReadAllText(IndexPath), null, DocOpts)!.AsObject();
        else
            root = new JsonObject { ["points"] = new JsonArray() };
        var points = root["points"]?.AsArray() ?? new JsonArray();
        root["points"] = points;

        var knownDeps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var knownIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in points)
        {
            if (p?["depCode"]?.GetValue<string>() is { } dc) knownDeps.Add(dc.Trim());
            if (p?["id"]?.GetValue<string>() is { } pid) knownIds.Add(pid);
        }
        foreach (var f in AppSettingsManager.GetAvailablePoints()) knownIds.Add(f);

        var added = new List<string>();
        foreach (var d in depts)
        {
            var dep = (d.Depcode ?? "").Trim();
            if (dep.Length == 0 || knownDeps.Contains(dep) || !IsRealOffice(d)) continue;

            var id = UniqueId(Slug(dep), knownIds);
            CreatePointFiles(id);
            points.Add(new JsonObject
            {
                ["id"] = id,
                ["name"] = dep,
                ["address"] = d.Address ?? "",
                ["region"] = d.Region ?? "",
                ["depCode"] = dep,
                ["composeConfigPath"] = $"layout/points/{id}.compose.json",
                ["ratesJsonPath"] = $"content/points/{id}/rates.json",
                ["enabled"] = true,
                ["autoAdded"] = true,
            });
            knownDeps.Add(dep);
            knownIds.Add(id);
            added.Add(id);
        }

        if (added.Count > 0)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(IndexPath)!);
            var tmp = IndexPath + ".tmp";
            File.WriteAllText(tmp, root.ToJsonString(WriteOpts));
            File.Move(tmp, IndexPath, overwrite: true);
        }
        return added;
    }

    /// <summary>A working exchange office: switched on, has live rates, not a mobile/website/archive sheet.</summary>
    private static bool IsRealOffice(DeptDto d)
    {
        // isActive comes as 0/1 (sometimes true/false)
        if (d.IsActive is { } a && (a.ValueKind == JsonValueKind.False || (a.ValueKind == JsonValueKind.Number && a.GetDouble() == 0)))
            return false;
        var dep = d.Depcode ?? "";
        var name = d.Depname ?? "";
        if (dep.Contains("АРХИВ", StringComparison.OrdinalIgnoreCase) || dep.Contains("ARCHIVE", StringComparison.OrdinalIgnoreCase)) return false;
        if (name.StartsWith("MOBILE", StringComparison.OrdinalIgnoreCase) || name.StartsWith("WEBSITE", StringComparison.OrdinalIgnoreCase)) return false;
        if (dep.StartsWith("Мобилка", StringComparison.OrdinalIgnoreCase) || dep.StartsWith("Вебсайт", StringComparison.OrdinalIgnoreCase)) return false;
        return d.Currencies.Any(c => c.IsActive && c.RateList.FirstOrDefault() is { Buy: > 0 });
    }

    private static void CreatePointFiles(string id)
    {
        var template = PickTemplate();

        // Compose: a copy of an existing point, own output, currencies picked automatically and laid out on first open.
        var composePath = Path.Combine(AppDir, "layout", "points", $"{id}.compose.json");
        if (!File.Exists(composePath))
        {
            JsonObject compose;
            try
            {
                compose = template.compose != null
                    ? JsonNode.Parse(File.ReadAllText(template.compose), null, DocOpts)!.AsObject()
                    : new JsonObject();
            }
            catch { compose = new JsonObject(); }

            compose["pointId"] = id;
            compose["sourceDir"] ??= "content/common";
            compose["outputFile"] = $"content/points/{id}/output/final.jpg";
            compose["needsArrange"] = true;
            compose.Remove("doubleSided");
            compose.Remove("splash");
            var gl = compose["gridLayout"]?.AsObject() ?? new JsonObject();
            gl["autoCodes"] = true;
            gl.Remove("overlays");   // the template's QR / picture belongs to the template point
            if (gl["columns"] is JsonArray cols)
                foreach (var c in cols.OfType<JsonObject>()) c.Remove("image");
            compose["gridLayout"] = gl;
            Directory.CreateDirectory(Path.GetDirectoryName(composePath)!);
            File.WriteAllText(composePath, compose.ToJsonString(WriteOpts));
        }

        // Point config: the template's controller settings, own paths.
        var configPath = Path.Combine(AppDir, "config", "points", $"{id}.json");
        if (!File.Exists(configPath))
        {
            JsonObject cfg;
            try
            {
                cfg = template.config != null
                    ? JsonNode.Parse(File.ReadAllText(template.config), null, DocOpts)!.AsObject()
                    : new JsonObject();
            }
            catch { cfg = new JsonObject(); }

            var lu = cfg["LedUpdater"]?.AsObject() ?? new JsonObject();
            lu["WatchFolder"] = $"content/points/{id}/output";
            lu["ScreenXmlPath"] ??= "config/screen.xml";
            lu["ComposeConfigPath"] = $"layout/points/{id}.compose.json";
            lu["RatesJsonPath"] = $"content/points/{id}/rates.json";
            lu["NetworkJsonPath"] = $"content/points/{id}/network.json";
            lu["RelayOutRoot"] = $"relay-output/{id}";
            // Card-specific values of the template point must not leak into the new one.
            lu["ForceRemoteRoot"] = "";
            lu["ControllerReloadUrl"] = "";
            lu.Remove("WifiSsid");
            cfg["LedUpdater"] = lu;
            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            File.WriteAllText(configPath, cfg.ToJsonString(WriteOpts));
        }

        Directory.CreateDirectory(Path.Combine(AppDir, "content", "points", id, "output"));
    }

    /// <summary>megapark (the standard 560×80 board) when present, otherwise any existing point.</summary>
    private static (string? compose, string? config) PickTemplate()
    {
        string Compose(string id) => Path.Combine(AppDir, "layout", "points", $"{id}.compose.json");
        string Config(string id) => Path.Combine(AppDir, "config", "points", $"{id}.json");

        foreach (var id in new[] { "megapark" }.Concat(AppSettingsManager.GetAvailablePoints()))
            if (File.Exists(Compose(id)))
                return (Compose(id), File.Exists(Config(id)) ? Config(id) : null);
        return (null, null);
    }

    private static string UniqueId(string baseId, HashSet<string> taken)
    {
        if (baseId.Length == 0) baseId = "point";
        var id = baseId;
        for (int n = 2; taken.Contains(id); n++) id = $"{baseId}-{n}";
        return id;
    }

    /// <summary>"Ритц-Палас" → "ritc-palas", "MEGA PARK" → "mega-park".</summary>
    internal static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Trim().ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (Translit.TryGetValue(ch, out var t)) sb.Append(t);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    private static readonly Dictionary<char, string> Translit = new()
    {
        ['а'] = "a", ['б'] = "b", ['в'] = "v", ['г'] = "g", ['д'] = "d", ['е'] = "e", ['ё'] = "e",
        ['ж'] = "zh", ['з'] = "z", ['и'] = "i", ['й'] = "y", ['к'] = "k", ['л'] = "l", ['м'] = "m",
        ['н'] = "n", ['о'] = "o", ['п'] = "p", ['р'] = "r", ['с'] = "s", ['т'] = "t", ['у'] = "u",
        ['ф'] = "f", ['х'] = "h", ['ц'] = "c", ['ч'] = "ch", ['ш'] = "sh", ['щ'] = "sch", ['ъ'] = "",
        ['ы'] = "y", ['ь'] = "", ['э'] = "e", ['ю'] = "yu", ['я'] = "ya",
        ['ә'] = "a", ['ғ'] = "g", ['қ'] = "k", ['ң'] = "n", ['ө'] = "o", ['ұ'] = "u", ['ү'] = "u",
        ['һ'] = "h", ['і'] = "i",
    };

    // ─── DTO ────────────────────────────────────────────────────────────────
    private sealed class DeptDto
    {
        public string? Depcode { get; init; }
        public string? Depname { get; init; }
        public string? Address { get; init; }
        public string? Region { get; init; }
        public JsonElement? IsActive { get; init; }
        public List<CurrencyDto> Currencies { get; init; } = [];
    }

    private sealed class CurrencyDto
    {
        public string Code { get; init; } = "";
        public bool IsActive { get; init; }
        public List<RateDto> RateList { get; init; } = [];
    }

    private sealed class RateDto
    {
        public decimal Buy { get; init; }
        public decimal Sale { get; init; }
    }
}
