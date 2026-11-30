using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fako.Models;

/// <summary>詳細表示で利用できる列（Rustyfiles の [columns] をベースに拡張）。</summary>
public enum DetailColumnId
{
    Name,
    Modified,
    Created,
    Kind,
    Size,
    Tags,
    Sync,
    Git,
    GitMessage,
    GitAuthor,
    GitDate,
    GitHash,
}

/// <summary>詳細表示の 1 列分の設定（表示有無・幅）。順序はリストの並びで決まる。</summary>
public sealed class DetailColumnConfig
{
    public DetailColumnId Id { get; set; }
    public bool Visible { get; set; } = true;
    public double Width { get; set; } = 120;

    public DetailColumnConfig Clone() => new() { Id = Id, Visible = Visible, Width = Width };

    public static string DisplayName(DetailColumnId id) => id switch
    {
        DetailColumnId.Name => "名前",
        DetailColumnId.Modified => "更新日時",
        DetailColumnId.Created => "作成日時",
        DetailColumnId.Kind => "種類",
        DetailColumnId.Size => "サイズ",
        DetailColumnId.Tags => "タグ",
        DetailColumnId.Sync => "同期状態",
        DetailColumnId.Git => "Git 状態",
        DetailColumnId.GitMessage => "Git メッセージ",
        DetailColumnId.GitAuthor => "Git 作成者",
        DetailColumnId.GitDate => "Git 日時",
        DetailColumnId.GitHash => "Git ハッシュ",
        _ => id.ToString(),
    };

    public static bool IsRightAligned(DetailColumnId id) => id == DetailColumnId.Size;

    public static double DefaultWidth(DetailColumnId id) => id switch
    {
        DetailColumnId.Name => 220,
        DetailColumnId.Modified => 135,
        DetailColumnId.Created => 135,
        DetailColumnId.Kind => 130,
        DetailColumnId.Size => 90,
        DetailColumnId.Tags => 130,
        DetailColumnId.Sync => 80,
        DetailColumnId.Git => 85,
        DetailColumnId.GitMessage => 200,
        DetailColumnId.GitAuthor => 120,
        DetailColumnId.GitDate => 130,
        DetailColumnId.GitHash => 80,
        _ => 120,
    };

    /// <summary>Rustyfiles の列設定から既定の列リストを組み立てる（名前列は常に先頭・表示）。</summary>
    public static List<DetailColumnConfig> FromRustyfiles(RustyfilesColumnSettings? rf)
    {
        rf ??= new RustyfilesColumnSettings();

        // Rustyfiles widths: [modified, created, kind, size], extra_widths: [tags, sync, git], git_widths: [message, author, date, hash]
        double W(List<double> list, int idx, DetailColumnId id) =>
            idx < list.Count && list[idx] >= 40 ? list[idx] : DefaultWidth(id);

        var defs = new Dictionary<DetailColumnId, DetailColumnConfig>
        {
            [DetailColumnId.Name] = new() { Id = DetailColumnId.Name, Visible = true, Width = rf.NameWidth >= 80 ? rf.NameWidth : 226 },
            [DetailColumnId.Modified] = new() { Id = DetailColumnId.Modified, Visible = rf.Modified, Width = W(rf.Widths, 0, DetailColumnId.Modified) },
            [DetailColumnId.Created] = new() { Id = DetailColumnId.Created, Visible = rf.Created, Width = W(rf.Widths, 1, DetailColumnId.Created) },
            [DetailColumnId.Kind] = new() { Id = DetailColumnId.Kind, Visible = rf.Kind, Width = W(rf.Widths, 2, DetailColumnId.Kind) },
            [DetailColumnId.Size] = new() { Id = DetailColumnId.Size, Visible = rf.Size, Width = W(rf.Widths, 3, DetailColumnId.Size) },
            [DetailColumnId.Tags] = new() { Id = DetailColumnId.Tags, Visible = rf.Tags, Width = W(rf.ExtraWidths, 0, DetailColumnId.Tags) },
            [DetailColumnId.Sync] = new() { Id = DetailColumnId.Sync, Visible = rf.Sync, Width = W(rf.ExtraWidths, 1, DetailColumnId.Sync) },
            [DetailColumnId.Git] = new() { Id = DetailColumnId.Git, Visible = rf.Git, Width = W(rf.ExtraWidths, 2, DetailColumnId.Git) },
            [DetailColumnId.GitMessage] = new() { Id = DetailColumnId.GitMessage, Visible = rf.GitMessage, Width = W(rf.GitWidths, 0, DetailColumnId.GitMessage) },
            [DetailColumnId.GitAuthor] = new() { Id = DetailColumnId.GitAuthor, Visible = rf.GitAuthor, Width = W(rf.GitWidths, 1, DetailColumnId.GitAuthor) },
            [DetailColumnId.GitDate] = new() { Id = DetailColumnId.GitDate, Visible = rf.GitDate, Width = W(rf.GitWidths, 2, DetailColumnId.GitDate) },
            [DetailColumnId.GitHash] = new() { Id = DetailColumnId.GitHash, Visible = rf.GitHash, Width = W(rf.GitWidths, 3, DetailColumnId.GitHash) },
        };

        var result = new List<DetailColumnConfig> { defs[DetailColumnId.Name] };
        var added = new HashSet<DetailColumnId> { DetailColumnId.Name };

        foreach (var raw in rf.Order)
        {
            if (TryParseRustyfilesColumnKey(raw, out var id) && added.Add(id))
                result.Add(defs[id]);
        }

        // 既定の並び（Rustyfiles 標準順）
        DetailColumnId[] standardOrder =
        {
            DetailColumnId.Modified,
            DetailColumnId.Created,
            DetailColumnId.Kind,
            DetailColumnId.Size,
            DetailColumnId.Tags,
            DetailColumnId.Sync,
            DetailColumnId.Git,
            DetailColumnId.GitMessage,
            DetailColumnId.GitAuthor,
            DetailColumnId.GitDate,
            DetailColumnId.GitHash,
        };
        foreach (var id in standardOrder)
        {
            if (added.Add(id)) result.Add(defs[id]);
        }
        return result;
    }

    public static bool TryParseRustyfilesColumnKey(string key, out DetailColumnId id)
    {
        switch (key.Trim().ToLowerInvariant())
        {
            case "name": id = DetailColumnId.Name; return true;
            case "modified": id = DetailColumnId.Modified; return true;
            case "created": id = DetailColumnId.Created; return true;
            case "kind": case "type": id = DetailColumnId.Kind; return true;
            case "size": id = DetailColumnId.Size; return true;
            case "tags": id = DetailColumnId.Tags; return true;
            case "sync": id = DetailColumnId.Sync; return true;
            case "git": id = DetailColumnId.Git; return true;
            case "git_message": id = DetailColumnId.GitMessage; return true;
            case "git_author": id = DetailColumnId.GitAuthor; return true;
            case "git_date": id = DetailColumnId.GitDate; return true;
            case "git_hash": id = DetailColumnId.GitHash; return true;
            default: id = default; return false;
        }
    }

    /// <summary>欠けている列を補完し、重複を取り除き、Name を先頭・表示固定に正規化する。</summary>
    public static List<DetailColumnConfig> Normalize(List<DetailColumnConfig>? columns, RustyfilesColumnSettings? fallback = null)
    {
        var defaults = FromRustyfiles(fallback);
        if (columns is null || columns.Count == 0) return defaults;

        var byId = new Dictionary<DetailColumnId, DetailColumnConfig>();
        var result = new List<DetailColumnConfig>();
        foreach (var c in columns)
        {
            if (c is null || byId.ContainsKey(c.Id)) continue;
            var copy = c.Clone();
            copy.Width = double.IsFinite(copy.Width) ? Math.Clamp(copy.Width, 40, 800) : DefaultWidth(copy.Id);
            if (copy.Id == DetailColumnId.Name) copy.Visible = true;
            byId[copy.Id] = copy;
            result.Add(copy);
        }

        // Name を必ず先頭に
        int nameIdx = result.FindIndex(c => c.Id == DetailColumnId.Name);
        if (nameIdx < 0)
        {
            var nameCol = defaults[0].Clone();
            result.Insert(0, nameCol);
            byId[DetailColumnId.Name] = nameCol;
        }
        else if (nameIdx > 0)
        {
            var nameCol = result[nameIdx];
            result.RemoveAt(nameIdx);
            result.Insert(0, nameCol);
        }

        foreach (var def in defaults)
        {
            if (!byId.ContainsKey(def.Id))
                result.Add(def.Clone());
        }
        return result;
    }
}

/// <summary>Rustyfiles の settings.toml の [columns] セクション。</summary>
public sealed class RustyfilesColumnSettings
{
    public bool Modified { get; set; } = true;
    public bool Created { get; set; }
    public bool Kind { get; set; } = true;
    public bool Size { get; set; } = true;
    public bool Tags { get; set; } = true;
    public bool Sync { get; set; } = true;
    public bool Git { get; set; } = true;
    public bool GitMessage { get; set; }
    public bool GitAuthor { get; set; }
    public bool GitDate { get; set; }
    public bool GitHash { get; set; }
    public double NameWidth { get; set; } = 226;
    public List<string> Order { get; set; } = new();
    public List<double> Widths { get; set; } = new() { 150, 150, 150, 100 };
    public List<double> ExtraWidths { get; set; } = new() { 130, 120, 182 };
    public List<double> GitWidths { get; set; } = new() { 240, 130, 140, 90 };
}

/// <summary>Rustyfiles の settings.toml の [menu] セクション。</summary>
public sealed class RustyfilesMenuSettings
{
    public bool Compress { get; set; } = true;
    public bool CopyPath { get; set; } = true;
    public bool CreateShortcut { get; set; } = true;
    public bool OpenInNewTab { get; set; } = true;
    public bool OpenInNewWindow { get; set; } = true;
    public bool Pin { get; set; } = true;
    public bool PreferClassicCommands { get; set; }
    public bool SendTo { get; set; } = true;
    public bool Shelf { get; set; } = true;
    public bool ShellSubmenu { get; set; } = true;
    public bool Tags { get; set; } = true;
    public bool Terminal { get; set; } = true;
}

/// <summary>Rustyfiles の settings.toml から読み取る主要設定。</summary>
public sealed class RustyfilesSettings
{
    public string Theme { get; set; } = "system";
    public string AccentColor { get; set; } = "";
    public string Backdrop { get; set; } = "mica";
    public double BackgroundOpacity { get; set; } = 0.2;
    public bool CompactItems { get; set; }
    public bool RowSelectionBox { get; set; } = true;
    public bool ShowExtensions { get; set; } = true;
    public bool ShowHidden { get; set; }
    public bool ShowDotFiles { get; set; } = true;
    public bool ShowSystemFiles { get; set; }
    public bool FoldersFirst { get; set; } = true;
    public bool FilesFirst { get; set; }
    public bool BinaryPrefixes { get; set; }
    public bool DecimalSizes { get; set; }
    public string DateFormat { get; set; } = "application";
    public string TextEditorPath { get; set; } = "";
    public string TerminalPath { get; set; } = "";
    public RustyfilesColumnSettings Columns { get; set; } = new();
    public RustyfilesMenuSettings Menu { get; set; } = new();

    /// <summary>TOML テキストをパースして RustyfilesSettings を返す。</summary>
    public static RustyfilesSettings ParseToml(string content)
    {
        var s = new RustyfilesSettings();
        if (string.IsNullOrWhiteSpace(content)) return s;

        string section = "";
        var lines = content.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = StripComment(lines[i]).Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim().ToLowerInvariant();
                continue;
            }
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;

            var key = line[..eq].Trim().ToLowerInvariant();
            var rawVal = line[(eq + 1)..].Trim();

            // 複数行配列を連結する
            while (rawVal.StartsWith('[') && !rawVal.EndsWith(']') && i + 1 < lines.Length)
            {
                i++;
                rawVal += " " + StripComment(lines[i]).Trim();
            }

            ApplyKeyValue(s, section, key, rawVal);
        }
        return s;
    }

    private static string StripComment(string line)
    {
        bool inDouble = false, inSingle = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"' && !inSingle && (i == 0 || line[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (c == '#' && !inDouble && !inSingle) return line[..i];
        }
        return line;
    }

    private static void ApplyKeyValue(RustyfilesSettings s, string section, string key, string raw)
    {
        if (section == "")
        {
            switch (key)
            {
                case "theme": s.Theme = ParseString(raw); break;
                case "accent_color": s.AccentColor = ParseString(raw); break;
                case "backdrop": s.Backdrop = ParseString(raw); break;
                case "background_opacity": if (ParseDouble(raw, out var op)) s.BackgroundOpacity = Math.Clamp(op, 0, 1); break;
                case "compact_items": if (ParseBool(raw, out var ci)) s.CompactItems = ci; break;
                case "row_selection_box": if (ParseBool(raw, out var rsb)) s.RowSelectionBox = rsb; break;
                case "show_extensions": if (ParseBool(raw, out var se)) s.ShowExtensions = se; break;
                case "show_hidden": if (ParseBool(raw, out var sh)) s.ShowHidden = sh; break;
                case "show_dot_files": if (ParseBool(raw, out var sdf)) s.ShowDotFiles = sdf; break;
                case "show_system_files": if (ParseBool(raw, out var ssf)) s.ShowSystemFiles = ssf; break;
                case "folders_first": if (ParseBool(raw, out var ff)) s.FoldersFirst = ff; break;
                case "files_first": if (ParseBool(raw, out var fif)) s.FilesFirst = fif; break;
                case "binary_prefixes": if (ParseBool(raw, out var bp)) s.BinaryPrefixes = bp; break;
                case "decimal_sizes": if (ParseBool(raw, out var ds)) s.DecimalSizes = ds; break;
                case "date_format": s.DateFormat = ParseString(raw); break;
                case "text_editor_path": s.TextEditorPath = ParseString(raw); break;
                case "terminal_path": s.TerminalPath = ParseString(raw); break;
            }
        }
        else if (section == "columns")
        {
            bool b;
            switch (key)
            {
                case "modified": if (ParseBool(raw, out b)) s.Columns.Modified = b; break;
                case "created": if (ParseBool(raw, out b)) s.Columns.Created = b; break;
                case "kind": if (ParseBool(raw, out b)) s.Columns.Kind = b; break;
                case "size": if (ParseBool(raw, out b)) s.Columns.Size = b; break;
                case "tags": if (ParseBool(raw, out b)) s.Columns.Tags = b; break;
                case "sync": if (ParseBool(raw, out b)) s.Columns.Sync = b; break;
                case "git": if (ParseBool(raw, out b)) s.Columns.Git = b; break;
                case "git_message": if (ParseBool(raw, out b)) s.Columns.GitMessage = b; break;
                case "git_author": if (ParseBool(raw, out b)) s.Columns.GitAuthor = b; break;
                case "git_date": if (ParseBool(raw, out b)) s.Columns.GitDate = b; break;
                case "git_hash": if (ParseBool(raw, out b)) s.Columns.GitHash = b; break;
                case "name_width": if (ParseDouble(raw, out var d)) s.Columns.NameWidth = d; break;
                case "order": s.Columns.Order = ParseStringArray(raw); break;
                case "widths": s.Columns.Widths = ParseDoubleArray(raw); break;
                case "extra_widths": s.Columns.ExtraWidths = ParseDoubleArray(raw); break;
                case "git_widths": s.Columns.GitWidths = ParseDoubleArray(raw); break;
            }
        }
        else if (section == "menu")
        {
            bool b;
            switch (key)
            {
                case "compress": if (ParseBool(raw, out b)) s.Menu.Compress = b; break;
                case "copy_path": if (ParseBool(raw, out b)) s.Menu.CopyPath = b; break;
                case "create_shortcut": if (ParseBool(raw, out b)) s.Menu.CreateShortcut = b; break;
                case "open_in_new_tab": if (ParseBool(raw, out b)) s.Menu.OpenInNewTab = b; break;
                case "open_in_new_window": if (ParseBool(raw, out b)) s.Menu.OpenInNewWindow = b; break;
                case "pin": if (ParseBool(raw, out b)) s.Menu.Pin = b; break;
                case "prefer_classic_commands": if (ParseBool(raw, out b)) s.Menu.PreferClassicCommands = b; break;
                case "send_to": if (ParseBool(raw, out b)) s.Menu.SendTo = b; break;
                case "shelf": if (ParseBool(raw, out b)) s.Menu.Shelf = b; break;
                case "shell_submenu": if (ParseBool(raw, out b)) s.Menu.ShellSubmenu = b; break;
                case "tags": if (ParseBool(raw, out b)) s.Menu.Tags = b; break;
                case "terminal": if (ParseBool(raw, out b)) s.Menu.Terminal = b; break;
            }
        }
    }

    private static bool ParseBool(string raw, out bool val)
    {
        if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)) { val = true; return true; }
        if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase)) { val = false; return true; }
        val = false;
        return false;
    }

    private static bool ParseDouble(string raw, out double val) =>
        double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out val);

    private static string ParseString(string raw)
    {
        if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'')
            return raw[1..^1];
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
        {
            var inner = raw[1..^1];
            return inner.Replace(@"\\", @"\").Replace("\\\"", "\"");
        }
        return raw;
    }

    private static List<string> ParseStringArray(string raw)
    {
        var list = new List<string>();
        if (!raw.StartsWith('[') || !raw.EndsWith(']')) return list;
        var inner = raw[1..^1].Trim();
        if (inner.Length == 0) return list;
        foreach (var part in SplitArrayItems(inner))
        {
            var item = ParseString(part.Trim());
            if (item.Length > 0) list.Add(item);
        }
        return list;
    }

    private static List<double> ParseDoubleArray(string raw)
    {
        var list = new List<double>();
        if (!raw.StartsWith('[') || !raw.EndsWith(']')) return list;
        var inner = raw[1..^1].Trim();
        if (inner.Length == 0) return list;
        foreach (var part in SplitArrayItems(inner))
        {
            if (ParseDouble(part.Trim(), out var d)) list.Add(d);
        }
        return list;
    }

    private static IEnumerable<string> SplitArrayItems(string inner)
    {
        bool inDouble = false, inSingle = false;
        int start = 0;
        for (int i = 0; i < inner.Length; i++)
        {
            char c = inner[i];
            if (c == '"' && !inSingle && (i == 0 || inner[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (c == ',' && !inDouble && !inSingle)
            {
                yield return inner[start..i];
                start = i + 1;
            }
        }
        if (start < inner.Length) yield return inner[start..];
    }
}

/// <summary>Rustyfiles の tags.json のタグ定義（TagDef）。</summary>
public sealed class RustyfilesTagDef
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("color")]
    public string Color { get; set; } = "#888888";
}

/// <summary>Rustyfiles の tags.json のファイル別タグ付与（Tagged）。</summary>
public sealed class RustyfilesTaggedItem
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("tags")]
    public List<int> Tags { get; set; } = new();
}

/// <summary>Rustyfiles の tags.json ルート構造（TagStore）。</summary>
public sealed class RustyfilesTagStore
{
    [JsonPropertyName("defs")]
    public List<RustyfilesTagDef> Defs { get; set; } = new();

    [JsonPropertyName("items")]
    public List<RustyfilesTaggedItem> Items { get; set; } = new();

    [JsonPropertyName("next_id")]
    public int NextId { get; set; } = 8;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Rustyfiles 標準の 7 色タグ定義。</summary>
    public static List<RustyfilesTagDef> DefaultDefs() => new()
    {
        new() { Id = 1, Name = "Red", Color = "#EF4444" },
        new() { Id = 2, Name = "Orange", Color = "#F97316" },
        new() { Id = 3, Name = "Yellow", Color = "#EAB308" },
        new() { Id = 4, Name = "Green", Color = "#22C55E" },
        new() { Id = 5, Name = "Blue", Color = "#3B82F6" },
        new() { Id = 6, Name = "Purple", Color = "#A855F7" },
        new() { Id = 7, Name = "Gray", Color = "#6B7280" },
    };

    public static RustyfilesTagStore CreateDefault() => new()
    {
        Defs = DefaultDefs(),
        Items = new(),
        NextId = 8,
    };

    public static RustyfilesTagStore ParseJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return CreateDefault();
        try
        {
            var store = JsonSerializer.Deserialize<RustyfilesTagStore>(json, JsonOptions);
            if (store is null) return CreateDefault();
            store.Defs ??= new();
            store.Items ??= new();
            if (store.Defs.Count == 0) store.Defs = DefaultDefs();
            int maxId = store.Defs.Count > 0 ? store.Defs.Max(d => d.Id) : 0;
            if (store.NextId <= maxId) store.NextId = maxId + 1;
            return store;
        }
        catch
        {
            return CreateDefault();
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>指定パスに付いているタグ定義を返す。</summary>
    public List<RustyfilesTagDef> GetTagsForPath(string path)
    {
        var item = Items.FirstOrDefault(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase));
        if (item is null || item.Tags.Count == 0) return new();
        var map = Defs.ToDictionary(d => d.Id);
        var list = new List<RustyfilesTagDef>();
        foreach (var id in item.Tags)
        {
            if (map.TryGetValue(id, out var def)) list.Add(def);
        }
        return list;
    }

    /// <summary>指定タグ ID が付いているファイルパス一覧を返す。</summary>
    public List<string> GetPathsForTag(int tagId) =>
        Items.Where(i => i.Tags.Contains(tagId) && !string.IsNullOrEmpty(i.Path))
             .Select(i => i.Path)
             .Distinct(StringComparer.OrdinalIgnoreCase)
             .ToList();

    /// <summary>指定パスにタグを付与／解除する。</summary>
    public bool SetTag(string path, int tagId, bool assign)
    {
        var item = Items.FirstOrDefault(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase));
        if (assign)
        {
            if (item is null)
            {
                Items.Add(new RustyfilesTaggedItem { Path = path, Tags = new List<int> { tagId } });
                return true;
            }
            if (!item.Tags.Contains(tagId))
            {
                item.Tags.Add(tagId);
                return true;
            }
            return false;
        }
        else
        {
            if (item is null) return false;
            bool removed = item.Tags.Remove(tagId);
            if (item.Tags.Count == 0) Items.Remove(item);
            return removed;
        }
    }

    /// <summary>新しいタグ定義を追加する。</summary>
    public RustyfilesTagDef AddTagDef(string name, string color)
    {
        var def = new RustyfilesTagDef { Id = NextId++, Name = name.Trim(), Color = color };
        Defs.Add(def);
        return def;
    }
}
