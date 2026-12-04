using System.Net.Http.Headers;

namespace HachidoriFfxiv.Stats;

public sealed record EcosystemLine(string GameUuid, string LineId, string GameName, string Text, double UnixSeconds, int Characters, string LineSource = "hook", string Speaker = "");
public sealed record EcosystemDailyEntry(string DateKey, string Title, int Characters, int Lines, double ActiveSeconds, int CardsMined = 0, string SourceKind = "");
public sealed record EcosystemImportResult(string DetectedFormat, int ImportedLines, int ImportedDays, int SkippedDuplicates, long TotalJapaneseChars);

/// <summary>Bidirectional codec for exSTATic, Rubi/LFG, GameSentenceMiner, Kechimochi, Tidepool/Telly, and SubMiner.</summary>
public static class EcosystemStatsCodec
{
    public const string DefaultGameUuid = "hachidori-ffxiv", DefaultGameName = "FINAL FANTASY XIV";
    public const string ExStaticLinesHeader = "uuid,given_identifier,name,line,time,characters,line_source,speaker";
    public const string ExStaticStatsHeader = "uuid,name,given_identifier,type,date,chars_read,lines_read,time_read,read_speed";
    public const string KechimochiActivityHeader = "Date,Log Name,Default Activity Type,Duration,Language,Characters,Activity Type,Notes,Media Variant";

    private static readonly Encoding Utf8Bom = new UTF8Encoding(true), Utf8NoBom = new UTF8Encoding(false);
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string FormatExStaticLineRow(EcosystemLine l) => string.Join(',',
        CsvField(l.GameUuid), CsvField(l.LineId), CsvField(l.GameName), CsvField(l.Text), l.UnixSeconds.ToString("F6", Inv),
        (l.Characters > 0 ? l.Characters : ReadingTimeRule.CountEcosystemChars(l.Text)).ToString(Inv), CsvField(string.IsNullOrEmpty(l.LineSource) ? "hook" : l.LineSource), CsvField(l.Speaker ?? ""));

    public static void AppendExStaticLines(string csvPath, IReadOnlyList<EcosystemLine> lines)
    {
        if (lines.Count == 0) return;
        EnsureDir(csvPath);
        using var stream = new FileStream(csvPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
        var start = stream.Seek(0, SeekOrigin.End);
        var needsHeader = start == 0;
        var sb = new StringBuilder();
        if (needsHeader) sb.Append(ExStaticLinesHeader).Append('\n');
        foreach (var line in lines) sb.Append(FormatExStaticLineRow(line)).Append('\n');
        var enc = needsHeader ? Utf8Bom : Utf8NoBom;
        try { var pre = enc.GetPreamble(); if (pre.Length > 0) stream.Write(pre); stream.Write(enc.GetBytes(sb.ToString())); stream.Flush(true); }
        catch { try { stream.SetLength(start); } catch { } throw; }
    }

    public static void BackupSqlite(string sourcePath, string destinationPath)
    {
        if (File.Exists(destinationPath)) File.Delete(destinationPath);
        EnsureDir(destinationPath);
        using var db = NativeSqlite.OpenReadWrite(sourcePath);
        db.Execute("VACUUM INTO ?1", destinationPath);
    }

    public static void ClearTidepoolSqlite(string sqlitePath)
    {
        if (!NativeSqlite.IsAvailable || !File.Exists(sqlitePath)) return;
        using var db = NativeSqlite.OpenReadWrite(sqlitePath);
        db.Execute(TidepoolSchemaSql);
        db.InTransaction(() => { foreach (var t in new[] { "lines_seen", "lines_played", "cards_mined", "game_lines", "episodes_played" }) db.Execute($"DELETE FROM {t}"); });
        try { db.Query("PRAGMA wal_checkpoint(TRUNCATE)"); } catch { }
    }

    private static void WriteCsv(string csvPath, string header, IEnumerable<string> rows)
    {
        EnsureDir(csvPath);
        using var w = new StreamWriter(csvPath, false, Utf8Bom) { NewLine = "\n" };
        w.WriteLine(header);
        foreach (var row in rows) w.WriteLine(row);
    }

    public static void WriteExStaticLinesCsv(string csvPath, IEnumerable<EcosystemLine> lines) => WriteCsv(csvPath, ExStaticLinesHeader, lines.Select(FormatExStaticLineRow));

    public static void WriteExStaticStatsCsv(string csvPath, IReadOnlyDictionary<string, DailyBucket> days, string gameName = DefaultGameName, string gameUuid = DefaultGameUuid) =>
        WriteCsv(csvPath, ExStaticStatsHeader, days.OrderBy(kv => kv.Key, StringComparer.Ordinal).Where(kv => kv.Value.JapaneseChars > 0 || kv.Value.Lines > 0).Select(kv =>
        {
            var sec = Math.Max(0.0, kv.Value.ActiveSeconds);
            return string.Join(',', CsvField(gameUuid), CsvField(gameName), CsvField(gameName), "vn", CsvField(kv.Key), kv.Value.JapaneseChars.ToString(Inv), kv.Value.Lines.ToString(Inv), sec.ToString("F2", Inv), (sec > 0 ? kv.Value.JapaneseChars / sec : 0.0).ToString("F6", Inv));
        }));

    public static void WriteKechimochiCsv(string csvPath, IReadOnlyDictionary<string, DailyBucket> days, string gameName = DefaultGameName, string activityType = "Playing", string mediaVariant = "Videogame")
    {
        var act = activityType is "Reading" or "Playing" or "Watching" or "Listening" or "None" ? activityType : "Playing";
        WriteCsv(csvPath, KechimochiActivityHeader, days.OrderBy(kv => kv.Key, StringComparer.Ordinal).Where(kv => kv.Value.JapaneseChars > 0 || kv.Value.Lines > 0).Select(kv =>
            string.Join(',', CsvField(kv.Key), CsvField(gameName), "Playing", Math.Max(1, (int)Math.Round(kv.Value.ActiveSeconds / 60.0)).ToString(Inv), "Japanese", kv.Value.JapaneseChars.ToString(Inv), CsvField(act), CsvField(kv.Value.CardsMined > 0 ? $"{kv.Value.Lines} lines, {kv.Value.CardsMined} cards mined" : $"{kv.Value.Lines} lines"), CsvField(mediaVariant))));
    }

    private const string TidepoolSchemaSql = """
        PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;
        CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        INSERT OR IGNORE INTO meta (key, value) VALUES ('writer', 'HachidoriFfxiv'), ('schema_version', '1'), ('about', 'FFXIV Japanese immersion log for Tidepool, GameSentenceMiner, and Rubi-compatible tooling. Times are unix milliseconds in Tidepool tables and unix seconds in lines_seen_exstatic and game_lines.');
        CREATE TABLE IF NOT EXISTS episodes_played (id INTEGER PRIMARY KEY, show_id INTEGER NOT NULL, show_title TEXT NOT NULL, show_title_native TEXT NOT NULL, anilist_id INTEGER, episode INTEGER NOT NULL, started_at INTEGER NOT NULL, ended_at INTEGER NOT NULL, seconds REAL NOT NULL DEFAULT 0, lines INTEGER NOT NULL DEFAULT 0, chars INTEGER NOT NULL DEFAULT 0, subtitles INTEGER NOT NULL DEFAULT 1);
        CREATE INDEX IF NOT EXISTS episodes_played_by_time ON episodes_played (ended_at);
        CREATE TABLE IF NOT EXISTS lines_played (id INTEGER PRIMARY KEY, session_id INTEGER NOT NULL REFERENCES episodes_played (id), played_at INTEGER NOT NULL, chars INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS lines_played_by_time ON lines_played (played_at);
        CREATE TABLE IF NOT EXISTS lines_seen (id INTEGER PRIMARY KEY, line_played INTEGER NOT NULL REFERENCES lines_played (id), session_id INTEGER NOT NULL REFERENCES episodes_played (id), seen_at INTEGER NOT NULL, text TEXT NOT NULL, speaker TEXT NOT NULL DEFAULT '', chars INTEGER NOT NULL, source TEXT NOT NULL DEFAULT 'hook', line_uid TEXT NOT NULL UNIQUE);
        CREATE INDEX IF NOT EXISTS lines_seen_by_time ON lines_seen (seen_at);
        CREATE TABLE IF NOT EXISTS cards_mined (id INTEGER PRIMARY KEY, note_id INTEGER NOT NULL, show_title TEXT NOT NULL, anilist_id INTEGER, episode INTEGER NOT NULL DEFAULT 0, mined_at INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS game_lines (id TEXT PRIMARY KEY, game_name TEXT NOT NULL, line_text TEXT NOT NULL, timestamp REAL NOT NULL, speaker TEXT NOT NULL DEFAULT '', chars INTEGER NOT NULL DEFAULT 0);
        CREATE INDEX IF NOT EXISTS game_lines_by_time ON game_lines (timestamp);
        CREATE VIEW IF NOT EXISTS lines_seen_exstatic AS SELECT 'hachidori-ffxiv' AS uuid, s.line_uid AS given_identifier, p.show_title AS name, s.text AS line, printf('%.6f', s.seen_at / 1000.0) AS time FROM lines_seen s JOIN episodes_played p ON p.id = s.session_id;
        """;

    public static void AppendTidepoolSqlite(string sqlitePath, IReadOnlyList<EcosystemLine> lines, double activeSecondsDelta, IReadOnlyList<(long NoteId, string Title, long MinedAtMs)>? minedCards = null)
    {
        if (!NativeSqlite.IsAvailable || (lines.Count == 0 && (minedCards is null || minedCards.Count == 0))) return;
        using var db = NativeSqlite.OpenReadWrite(sqlitePath);
        db.Execute(TidepoolSchemaSql);
        db.InTransaction(() =>
        {
            if (lines.Count > 0)
            {
                long firstMs = (long)Math.Round(lines[0].UnixSeconds * 1000.0), lastMs = (long)Math.Round(lines[^1].UnixSeconds * 1000.0), insertedChars = 0;
                var sessionId = FindOrCreateTidepoolSession(db, lines[0].GameName, firstMs);
                var insertedLines = 0;
                foreach (var l in lines)
                {
                    if (db.Query("SELECT 1 FROM lines_seen WHERE line_uid = ?1 LIMIT 1", l.LineId).Count > 0) continue;
                    var (atMs, chars) = ((long)Math.Round(l.UnixSeconds * 1000.0), l.Characters > 0 ? l.Characters : ReadingTimeRule.CountEcosystemChars(l.Text));
                    db.Execute("INSERT INTO lines_played (session_id, played_at, chars) VALUES (?1, ?2, ?3)", sessionId, atMs, chars);
                    db.Execute("INSERT INTO lines_seen (line_played, session_id, seen_at, text, speaker, chars, source, line_uid) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)", db.LastInsertRowId(), sessionId, atMs, l.Text, l.Speaker ?? "", chars, l.LineSource, l.LineId);
                    db.Execute("INSERT OR IGNORE INTO game_lines (id, game_name, line_text, timestamp, speaker, chars) VALUES (?1, ?2, ?3, ?4, ?5, ?6)", l.LineId, l.GameName, l.Text, l.UnixSeconds, l.Speaker ?? "", chars);
                    insertedLines++; insertedChars += chars;
                }
                if (insertedLines > 0 || activeSecondsDelta > 0) db.Execute("UPDATE episodes_played SET ended_at = MAX(ended_at, ?2), seconds = seconds + ?3, lines = lines + ?4, chars = chars + ?5 WHERE id = ?1", sessionId, lastMs, Math.Max(0.0, activeSecondsDelta), insertedLines, insertedChars);
            }
            if (minedCards is not null) foreach (var (noteId, title, minedAtMs) in minedCards) db.Execute("INSERT INTO cards_mined (note_id, show_title, anilist_id, episode, mined_at) VALUES (?1, ?2, NULL, 0, ?3)", noteId, string.IsNullOrWhiteSpace(title) ? DefaultGameName : title, minedAtMs);
        });
    }

    private static long FindOrCreateTidepoolSession(NativeSqlite db, string gameTitle, long timestampMs)
    {
        var rows = db.Query("SELECT id, ended_at FROM episodes_played WHERE show_title = ?1 ORDER BY ended_at DESC LIMIT 1", gameTitle);
        if (rows.Count > 0 && rows[0][0] is long id && rows[0][1] is long endedAt && Math.Abs(timestampMs - endedAt) <= 30L * 60L * 1000L) return id;
        db.Execute("INSERT INTO episodes_played (show_id, show_title, show_title_native, anilist_id, episode, started_at, ended_at, seconds, lines, chars, subtitles) VALUES (1, ?1, 'ファイナルファンタジーXIV', NULL, 0, ?2, ?2, 0, 0, 0, 1)", gameTitle, timestampMs);
        return db.LastInsertRowId();
    }

    public static async Task<(bool Ok, string Message)> PushToGsmAsync(string gsmBaseUrl, string exStaticCsvPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(gsmBaseUrl)) return (false, "GSM URL is empty.");
        if (JsonUtil.NormalizeHttpUrl(gsmBaseUrl) is not { } baseUrl) return (false, "GSM URL must be a valid http:// or https:// address without embedded credentials.");
        if (!File.Exists(exStaticCsvPath)) return (false, "No history CSV found yet. Read some dialogue first.");
        var url = baseUrl + "/api/import-exstatic";
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        using var form = new MultipartFormDataContent();
        using var fileContent = new ByteArrayContent(await File.ReadAllBytesAsync(exStaticCsvPath, ct).ConfigureAwait(false));
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        form.Add(fileContent, "file", Path.GetFileName(exStaticCsvPath));
        try
        {
            using var resp = await client.PostAsync(url, form, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (false, $"GSM returned {(int)resp.StatusCode}: {ExtractJsonField(body, "error") ?? body}");
            var msg = ExtractJsonField(body, "message");
            return (true, string.IsNullOrWhiteSpace(msg) ? "Synced to GameSentenceMiner." : msg);
        }
        catch (Exception ex) { return (false, $"Could not reach GSM at {url}: {ex.Message}"); }
    }

    public static (string Format, List<EcosystemLine> Lines, List<EcosystemDailyEntry> Daily) ReadImportFile(string filePath, string? titleFilter = null)
    {
        if (!File.Exists(filePath)) throw new FileNotFoundException("Import file not found.", filePath);
        return Path.GetExtension(filePath).ToLowerInvariant() is ".sqlite" or ".sqlite3" or ".db" ? ReadSqliteImport(filePath, titleFilter?.Trim() ?? "") : ReadCsvImport(filePath, titleFilter?.Trim() ?? "");
    }

    private readonly struct CsvRow(List<string> row, Dictionary<string, int> headers)
    {
        public string Get(string col) => headers.TryGetValue(col, out var i) && i < row.Count ? row[i].Trim() : "";
        public int Int(string col, int fallback = 0) => int.TryParse(Get(col), NumberStyles.Integer, Inv, out var v) ? v : fallback;
        public double Double(string col, double fallback = 0) => double.TryParse(Get(col), NumberStyles.Float, Inv, out var v) ? v : fallback;
        public bool TryDouble(string col, out double v) => double.TryParse(Get(col), NumberStyles.Float, Inv, out v);
    }

    private static bool MatchesFilter(string name, string filter) => filter.Length == 0 || name.Contains(filter, StringComparison.OrdinalIgnoreCase);

    private static (string, List<EcosystemLine>, List<EcosystemDailyEntry>) ReadCsvImport(string filePath, string filter)
    {
        var content = File.ReadAllText(filePath, Encoding.UTF8).TrimStart('\uFEFF');
        var rows = ParseCsv(content);
        if (rows.Count < 2) throw new InvalidDataException("CSV file has no data rows.");
        var headers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < rows[0].Count; i++) if (rows[0][i].Trim() is { Length: > 0 } h) headers.TryAdd(h, i);
        bool HasAll(params string[] cols) => cols.All(headers.ContainsKey);

        if (HasAll("uuid", "given_identifier", "name", "line", "time"))
        {
            var lines = new List<EcosystemLine>(rows.Count - 1);
            for (var r = 1; r < rows.Count; r++)
            {
                var c = new CsvRow(rows[r], headers);
                var (name, text) = (c.Get("name"), c.Get("line"));
                if (text.Length == 0 || !MatchesFilter(name, filter) || !c.TryDouble("time", out var unixSec)) continue;
                if (unixSec > 100_000_000_000.0) unixSec /= 1000.0;
                if (unixSec is < 0 or > 32_503_680_000.0) continue;
                var (uuid, lineId) = (c.Get("uuid"), c.Get("given_identifier"));
                var chars = headers.ContainsKey("characters") && int.TryParse(c.Get("characters"), NumberStyles.Integer, Inv, out var pc) ? pc : ReadingTimeRule.CountEcosystemChars(text);
                lines.Add(new(uuid.Length > 0 ? uuid : DefaultGameUuid, lineId.Length > 0 ? lineId : $"{uuid}-{unixSec:F6}-{r}", name.Length > 0 ? name : DefaultGameName, text, unixSec, chars, headers.ContainsKey("line_source") ? c.Get("line_source") : "hook", c.Get("speaker")));
            }
            return (HasAll("platform", "title_id") ? "Rubi History CSV" : "ExStatic / GSM Lines CSV", lines, []);
        }

        if (HasAll("date", "chars_read"))
        {
            var daily = new List<EcosystemDailyEntry>();
            for (var r = 1; r < rows.Count; r++)
            {
                var c = new CsvRow(rows[r], headers);
                var (dateKey, title) = (NormalizeDateKey(c.Get("date")), headers.ContainsKey("name") ? c.Get("name") : DefaultGameName);
                if (dateKey is null || !MatchesFilter(title, filter)) continue;
                int chars = (int)Math.Round(c.Double("chars_read")), linesCount = c.Int("lines_read");
                if (chars > 0 || linesCount > 0) daily.Add(new(dateKey, title, chars, linesCount, Math.Max(0, c.Double("time_read")), 0, "exSTATic"));
            }
            return ("exSTATic Stats CSV", [], daily);
        }

        if (HasAll("Date", "Log Name", "Duration"))
        {
            var daily = new List<EcosystemDailyEntry>();
            for (var r = 1; r < rows.Count; r++)
            {
                var c = new CsvRow(rows[r], headers);
                var (dateKey, title) = (NormalizeDateKey(c.Get("Date")), c.Get("Log Name"));
                if (dateKey is null || !MatchesFilter(title, filter)) continue;
                double minutes = c.Double("Duration"); int chars = c.Int("Characters");
                if (chars > 0 || minutes > 0) daily.Add(new(dateKey, title, Math.Max(0, chars), Math.Max(1, chars / 25), Math.Max(0, minutes * 60.0), 0, "Kechimochi"));
            }
            return ("Kechimochi Activity CSV", [], daily);
        }

        throw new InvalidDataException($"Unrecognized CSV headers ({string.Join(", ", headers.Keys.Take(8))}). Expected ExStatic/Rubi/GSM Lines CSV, exSTATic Stats CSV, or Kechimochi Activity CSV.");
    }

    private static (string, List<EcosystemLine>, List<EcosystemDailyEntry>) ReadSqliteImport(string sqlitePath, string filter)
    {
        if (!NativeSqlite.IsAvailable) throw new PlatformNotSupportedException("Native SQLite (e_sqlite3) is not available on this runtime.");
        using var db = NativeSqlite.OpenReadOnly(sqlitePath);

        if (db.TableExists("lines_seen_exstatic"))
        {
            var lines = new List<EcosystemLine>();
            foreach (var r in db.Query("SELECT uuid, given_identifier, name, line, time FROM lines_seen_exstatic ORDER BY CAST(time AS REAL) ASC"))
            {
                var (name, text) = (AsString(r[2]), AsString(r[3]).Trim());
                if (text.Length == 0 || !MatchesFilter(name, filter)) continue;
                var ts = AsDouble(r[4]);
                lines.Add(new(AsString(r[0]), AsString(r[1]), name, text, ts > 100_000_000_000.0 ? ts / 1000.0 : ts, ReadingTimeRule.CountEcosystemChars(text), "hook"));
            }
            return ("Tidepool / Telly SQLite", lines, []);
        }

        if (db.TableExists("game_lines"))
        {
            var cols = db.GetColumnNames("game_lines");
            string nameCol = cols.Contains("game_name") ? "game_name" : cols.Contains("scene") ? "scene" : "''", textCol = cols.Contains("line_text") ? "line_text" : cols.Contains("text") ? "text" : "''",
                   idCol = cols.Contains("id") ? "id" : "rowid", timeCol = cols.Contains("timestamp") ? "timestamp" : "0", gidCol = cols.Contains("game_id") ? "game_id" : "'gsm'";
            var lines = new List<EcosystemLine>();
            foreach (var r in db.Query($"SELECT {gidCol}, {idCol}, {nameCol}, {textCol}, {timeCol} FROM game_lines ORDER BY {timeCol} ASC"))
            {
                var (name, text, ts) = (AsString(r[2]), AsString(r[3]).Trim(), ParseFlexibleTimestamp(r[4]));
                if (text.Length == 0 || !MatchesFilter(name, filter) || ts <= 0) continue;
                var gid = AsString(r[0]);
                lines.Add(new(gid.Length > 0 ? gid : "gsm", $"gsm-{AsString(r[1])}", name.Length > 0 ? name : DefaultGameName, text, ts, ReadingTimeRule.CountEcosystemChars(text), "hook"));
            }
            return ("GameSentenceMiner / LFG SQLite", lines, []);
        }

        if (db.TableExists("imm_sessions") && db.TableExists("imm_videos"))
        {
            var daily = new List<EcosystemDailyEntry>();
            foreach (var r in db.Query("SELECT s.started_at_ms, v.canonical_title, s.active_watched_ms, s.lines_seen, s.tokens_seen, s.cards_mined FROM imm_sessions s JOIN imm_videos v ON v.video_id = s.video_id ORDER BY CAST(s.started_at_ms AS INTEGER) ASC"))
            {
                var (title, startMs) = (AsString(r[1]), AsDouble(r[0]));
                if (!MatchesFilter(title, filter) || startMs <= 0) continue;
                int lineCount = (int)Math.Max(0, AsDouble(r[3])), tokens = (int)Math.Max(0, AsDouble(r[4]));
                daily.Add(new(DateTimeOffset.FromUnixTimeMilliseconds((long)startMs).LocalDateTime.ToString("yyyy-MM-dd", Inv), title, tokens > 0 ? tokens * 2 : lineCount * 16, lineCount, Math.Max(0, AsDouble(r[2]) / 1000.0), (int)Math.Max(0, AsDouble(r[5])), "SubMiner"));
            }
            return ("SubMiner SQLite", [], daily);
        }

        if (db.TableExists("episodes_played"))
        {
            var daily = new List<EcosystemDailyEntry>();
            foreach (var r in db.Query("SELECT ended_at, show_title, seconds, lines, chars FROM episodes_played ORDER BY ended_at ASC"))
            {
                var (title, endedMs) = (AsString(r[1]), AsDouble(r[0]));
                if (!MatchesFilter(title, filter) || endedMs <= 0) continue;
                daily.Add(new(DateTimeOffset.FromUnixTimeMilliseconds((long)endedMs).LocalDateTime.ToString("yyyy-MM-dd", Inv), title, (int)AsDouble(r[4]), (int)AsDouble(r[3]), AsDouble(r[2]), 0, "Tidepool"));
            }
            return ("Tidepool / Telly SQLite", [], daily);
        }

        throw new InvalidDataException("Unrecognized SQLite schema. Supported: GSM (gsm.db), SubMiner (immersion.sqlite), Tidepool/Telly (telly-log.sqlite), and LearnFromGames (lfg.db).");
    }

    public static string CsvField(string value) => string.IsNullOrEmpty(value) ? "" : value.IndexOfAny([',', '"', '\n', '\r']) < 0 ? value : $"\"{value.Replace("\"", "\"\"")}\"";

    public static List<List<string>> ParseCsv(string content)
    {
        var (rows, row, field, inQuotes) = (new List<List<string>>(), new List<string>(), new StringBuilder(), false);
        void EndRow() { row.Add(field.ToString()); field.Clear(); if (row.Count > 1 || row[0].Length > 0) rows.Add(row); row = []; }
        for (var i = 0; i < content.Length; i++)
        {
            var c = content[i];
            if (inQuotes) { if (c == '"' && i + 1 < content.Length && content[i + 1] == '"') { field.Append('"'); i++; } else if (c == '"') inQuotes = false; else field.Append(c); }
            else if (c == '"' && field.Length == 0) inQuotes = true;
            else if (c == ',') { row.Add(field.ToString()); field.Clear(); }
            else if (c is '\r' or '\n') { if (c == '\r' && i + 1 < content.Length && content[i + 1] == '\n') i++; EndRow(); }
            else field.Append(c);
        }
        if (field.Length > 0 || row.Count > 0) EndRow();
        return rows;
    }

    private static void EnsureDir(string path) { if (Path.GetDirectoryName(path) is { Length: > 0 } d) Directory.CreateDirectory(d); }

    private static string? NormalizeDateKey(string raw)
    {
        raw = raw.Trim();
        return raw.Length == 0 ? null
            : DateTime.TryParseExact(raw, ["yyyy-MM-dd", "yyyy/MM/dd", "yyyy-M-d", "yyyy/M/d"], Inv, DateTimeStyles.None, out var d) ? d.ToString("yyyy-MM-dd", Inv)
            : DateTime.TryParseExact(raw, ["yyyy-MM", "yyyy/MM"], Inv, DateTimeStyles.None, out var m) ? m.ToString("yyyy-MM-01", Inv) : null;
    }

    private static double ParseFlexibleTimestamp(object? val)
    {
        static double Norm(double v) => v > 100_000_000_000.0 ? v / 1000.0 : v;
        if (val is long l) return Norm(l);
        if (val is double d) return Norm(d);
        var s = AsString(val).Trim();
        return double.TryParse(s, NumberStyles.Float, Inv, out var parsed) ? Norm(parsed) : DateTimeOffset.TryParse(s, Inv, DateTimeStyles.AssumeUniversal, out var dto) ? dto.ToUnixTimeMilliseconds() / 1000.0 : 0;
    }

    private static string AsString(object? val) => val switch { null => "", string s => s, IFormattable f => f.ToString(null, Inv), _ => val.ToString() ?? "" };
    private static double AsDouble(object? val) => val switch { double d => d, long l => l, int i => i, string s when double.TryParse(s, NumberStyles.Float, Inv, out var p) => p, _ => 0 };

    private static string? ExtractJsonField(string json, string property)
    {
        try { using var doc = JsonDocument.Parse(json); return doc.RootElement.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null; }
        catch (JsonException ex) { DiagnosticLog.Fault("stats", ex, $"Unparseable JSON while reading '{property}'", DiagLevel.Debug); return null; }
    }
}
