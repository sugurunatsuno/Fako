using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Text;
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

/// <summary>
/// Rustyfiles の settings.toml から読み取る主要設定。
/// <para>
/// 隠しファイル系（<c>show_hidden</c> / <c>show_dot_files</c> / <c>show_system_files</c>）と
/// <c>backdrop</c>、<c>row_selection_box</c> は意図的に読み取らない（再追加しないこと）。
/// Fako は隠しファイルの表示をエクスプローラーの表示設定に合わせており、Rustyfiles 側の値で上書きすると
/// 「見えていたファイルが急に消える」事故になる。<c>backdrop</c>（Mica）はフェンスが独自の背景色と
/// 不透明度で描くため適用先が無い。<c>row_selection_box</c> は、Fako の項目の外枠が
/// アイコン表示ではタイル幅、一覧・詳細表示では行幅に一致しており（＝どちらの見た目も既に成立している）、
/// 切り替えても差が出ないため読み取らない。
/// </para>
/// </summary>
public sealed class RustyfilesSettings
{
    public string Theme { get; set; } = "system";
    public string AccentColor { get; set; } = "";
    public double BackgroundOpacity { get; set; } = 0.2;
    public bool CompactItems { get; set; }
    public bool ShowExtensions { get; set; } = true;
    public bool FoldersFirst { get; set; } = true;
    public bool FilesFirst { get; set; }
    public bool BinaryPrefixes { get; set; }
    public bool DecimalSizes { get; set; }
    public string DateFormat { get; set; } = "application";
    public string TextEditorPath { get; set; } = "";
    public string TerminalPath { get; set; } = "";
    public RustyfilesColumnSettings Columns { get; set; } = new();
    public RustyfilesMenuSettings Menu { get; set; } = new();

    /// <summary>TOML テキストをパースして RustyfilesSettings を返す（解析できなければ既定値）。</summary>
    public static RustyfilesSettings ParseToml(string content) =>
        TryParseToml(content, out var settings) ? settings : new RustyfilesSettings();

    /// <summary>
    /// TOML テキストを解析する。読み切れて既知キーが 1 件以上あったときだけ true を返す。
    /// 空・途中で切れている・既知キーが無い（書式変更）のときは false。
    /// </summary>
    internal static bool TryParseToml(string content, out RustyfilesSettings settings) =>
        TryParseToml(content, out settings, out _);

    /// <summary>解析の成否に加えて、失敗した理由も返す版（呼び出し側のログ用）。</summary>
    internal static bool TryParseToml(string content, out RustyfilesSettings settings, out string? failure)
    {
        settings = new RustyfilesSettings();
        failure = null;
        if (string.IsNullOrWhiteSpace(content))
        {
            failure = "内容が空です";
            return false;
        }

        var scanner = new RustyfilesTomlScanner(content);
        scanner.Scan();

        int recognized = 0;
        bool invalidEscape = false;
        foreach (var entry in scanner.Entries)
        {
            if (ApplyKeyValue(settings, entry.Section, entry.Key, entry.Raw, ref invalidEscape)) recognized++;
        }

        if (scanner.IsTruncated)
        {
            failure = "書き込み途中の内容の可能性があります（閉じていない配列・文字列）";
            return false;
        }
        if (invalidEscape)
        {
            // 範囲外・サロゲートのコードポイント。例外にせず「解析失敗」として前回値を保持させる
            failure = "文字列エスケープに不正なコードポイント（範囲外・サロゲート）があります";
            return false;
        }
        if (recognized == 0)
        {
            failure = "既知のキーが 1 件もありません（書式が変わった可能性）";
            return false;
        }
        return true;
    }

    /// <summary>
    /// 1 エントリを設定へ反映する。既知のキーだったときだけ true を返す（未知のキー・セクションは無視）。
    /// <paramref name="invalidEscape"/> は、文字列エスケープに不正なコードポイントがあったときに立てる
    /// （例外にせず解析全体を失敗させるため）。
    /// </summary>
    private static bool ApplyKeyValue(RustyfilesSettings s, string section, string key, string raw, ref bool invalidEscape)
    {
        switch (section)
        {
            case "":
                switch (key)
                {
                    case "theme": s.Theme = ParseString(raw, ref invalidEscape); return true;
                    case "accent_color": s.AccentColor = ParseString(raw, ref invalidEscape); return true;
                    case "background_opacity":
                        if (ParseDouble(raw, out var op)) s.BackgroundOpacity = Math.Clamp(op, 0, 1);
                        return true;
                    case "compact_items": if (ParseBool(raw, out var ci)) s.CompactItems = ci; return true;
                    case "show_extensions": if (ParseBool(raw, out var se)) s.ShowExtensions = se; return true;
                    case "folders_first": if (ParseBool(raw, out var ff)) s.FoldersFirst = ff; return true;
                    case "files_first": if (ParseBool(raw, out var fif)) s.FilesFirst = fif; return true;
                    case "binary_prefixes": if (ParseBool(raw, out var bp)) s.BinaryPrefixes = bp; return true;
                    case "decimal_sizes": if (ParseBool(raw, out var ds)) s.DecimalSizes = ds; return true;
                    case "date_format": s.DateFormat = ParseString(raw, ref invalidEscape); return true;
                    case "text_editor_path": s.TextEditorPath = ParseString(raw, ref invalidEscape); return true;
                    case "terminal_path": s.TerminalPath = ParseString(raw, ref invalidEscape); return true;
                }
                return false;

            case "columns":
                bool b;
                switch (key)
                {
                    case "modified": if (ParseBool(raw, out b)) s.Columns.Modified = b; return true;
                    case "created": if (ParseBool(raw, out b)) s.Columns.Created = b; return true;
                    case "kind": if (ParseBool(raw, out b)) s.Columns.Kind = b; return true;
                    case "size": if (ParseBool(raw, out b)) s.Columns.Size = b; return true;
                    case "tags": if (ParseBool(raw, out b)) s.Columns.Tags = b; return true;
                    case "sync": if (ParseBool(raw, out b)) s.Columns.Sync = b; return true;
                    case "git": if (ParseBool(raw, out b)) s.Columns.Git = b; return true;
                    case "git_message": if (ParseBool(raw, out b)) s.Columns.GitMessage = b; return true;
                    case "git_author": if (ParseBool(raw, out b)) s.Columns.GitAuthor = b; return true;
                    case "git_date": if (ParseBool(raw, out b)) s.Columns.GitDate = b; return true;
                    case "git_hash": if (ParseBool(raw, out b)) s.Columns.GitHash = b; return true;
                    case "name_width": if (ParseDouble(raw, out var d)) s.Columns.NameWidth = d; return true;
                    case "order":
                        if (TryParseStringArray(raw, ref invalidEscape, out var order)) s.Columns.Order = order;
                        return true;
                    case "widths":
                        if (TryParseDoubleArray(raw, out var widths)) s.Columns.Widths = widths;
                        return true;
                    case "extra_widths":
                        if (TryParseDoubleArray(raw, out var extraWidths)) s.Columns.ExtraWidths = extraWidths;
                        return true;
                    case "git_widths":
                        if (TryParseDoubleArray(raw, out var gitWidths)) s.Columns.GitWidths = gitWidths;
                        return true;
                }
                return false;

            case "menu":
                bool mb;
                switch (key)
                {
                    case "compress": if (ParseBool(raw, out mb)) s.Menu.Compress = mb; return true;
                    case "copy_path": if (ParseBool(raw, out mb)) s.Menu.CopyPath = mb; return true;
                    case "create_shortcut": if (ParseBool(raw, out mb)) s.Menu.CreateShortcut = mb; return true;
                    case "open_in_new_tab": if (ParseBool(raw, out mb)) s.Menu.OpenInNewTab = mb; return true;
                    case "open_in_new_window": if (ParseBool(raw, out mb)) s.Menu.OpenInNewWindow = mb; return true;
                    case "pin": if (ParseBool(raw, out mb)) s.Menu.Pin = mb; return true;
                    case "prefer_classic_commands": if (ParseBool(raw, out mb)) s.Menu.PreferClassicCommands = mb; return true;
                    case "send_to": if (ParseBool(raw, out mb)) s.Menu.SendTo = mb; return true;
                    case "shelf": if (ParseBool(raw, out mb)) s.Menu.Shelf = mb; return true;
                    case "shell_submenu": if (ParseBool(raw, out mb)) s.Menu.ShellSubmenu = mb; return true;
                    case "tags": if (ParseBool(raw, out mb)) s.Menu.Tags = mb; return true;
                    case "terminal": if (ParseBool(raw, out mb)) s.Menu.Terminal = mb; return true;
                }
                return false;

            default:
                // [[...]] セクションなど未知のセクションは読み飛ばす
                return false;
        }
    }

    private static bool ParseBool(string raw, out bool val)
    {
        if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)) { val = true; return true; }
        if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase)) { val = false; return true; }
        val = false;
        return false;
    }

    private static bool ParseDouble(string raw, out double val)
    {
        val = 0;
        if (raw.Length == 0) return false;
        // TOML は数値の桁区切りに '_' を許す（1_000 など）
        var text = raw.IndexOf('_') >= 0 ? raw.Replace("_", "") : raw;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out val);
    }

    /// <summary>文字列値をデコードする（クォートの種類と複数行文字列に対応）。</summary>
    private static string ParseString(string raw, ref bool invalidEscape)
    {
        if (raw.Length >= 6 && raw.StartsWith("\"\"\"", StringComparison.Ordinal) && raw.EndsWith("\"\"\"", StringComparison.Ordinal))
            return DecodeEscapes(TrimMultilineString(raw[3..^3]), ref invalidEscape);
        if (raw.Length >= 6 && raw.StartsWith("'''", StringComparison.Ordinal) && raw.EndsWith("'''", StringComparison.Ordinal))
            return TrimMultilineString(raw[3..^3]);
        if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'')
            return raw[1..^1];
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
            return DecodeEscapes(raw[1..^1], ref invalidEscape);
        return raw;
    }

    /// <summary>複数行文字列の先頭にある改行 1 つを落とす（TOML の仕様）。</summary>
    private static string TrimMultilineString(string inner)
    {
        if (inner.StartsWith("\r\n", StringComparison.Ordinal)) return inner[2..];
        if (inner.StartsWith("\n", StringComparison.Ordinal)) return inner[1..];
        return inner;
    }

    /// <summary>
    /// 基本文字列（ダブルクォート）のエスケープをデコードする。
    /// <paramref name="invalidEscape"/> は、Unicode エスケープが範囲外・サロゲート（スカラー値でない）
    /// だったときに立てる。<c>\UFFFFFFFF</c> は int へ畳むと負になり、<c>char.ConvertFromUtf32</c> が
    /// <see cref="ArgumentOutOfRangeException"/> を投げていた（例外ではなく解析失敗として扱う）。
    /// </summary>
    private static string DecodeEscapes(string inner, ref bool invalidEscape)
    {
        if (inner.IndexOf('\\') < 0) return inner;

        var sb = new StringBuilder(inner.Length);
        for (int i = 0; i < inner.Length; i++)
        {
            char c = inner[i];
            if (c != '\\' || i + 1 >= inner.Length)
            {
                sb.Append(c);
                continue;
            }

            char e = inner[i + 1];
            switch (e)
            {
                case '\\': sb.Append('\\'); i++; break;
                case '"': sb.Append('"'); i++; break;
                case '\'': sb.Append('\''); i++; break;
                case 'n': sb.Append('\n'); i++; break;
                case 't': sb.Append('\t'); i++; break;
                case 'r': sb.Append('\r'); i++; break;
                case 'b': sb.Append('\b'); i++; break;
                case 'f': sb.Append('\f'); i++; break;
                case 'e': sb.Append('\u001B'); i++; break;
                case 'u':
                    if (!TryReadHex(inner, i + 2, 4, out var code))
                    {
                        sb.Append(c);   // 壊れたエスケープはそのまま残す
                        break;
                    }
                    i += 5;
                    if (!IsUnicodeScalar(code))
                    {
                        invalidEscape = true;
                        break;
                    }
                    sb.Append((char)code);
                    break;
                case 'U':
                    if (!TryReadHex(inner, i + 2, 8, out var longCode))
                    {
                        sb.Append(c);
                        break;
                    }
                    i += 9;
                    if (!IsUnicodeScalar(longCode))
                    {
                        invalidEscape = true;
                        break;
                    }
                    sb.Append(char.ConvertFromUtf32((int)longCode));
                    break;
                case '\n':
                    // 行末のバックスラッシュ（複数行文字列の折り返し）: 改行と続く空白を捨てる
                    i++;
                    while (i + 1 < inner.Length && inner[i + 1] is ' ' or '\t' or '\r' or '\n') i++;
                    break;
                case '\r':
                    // CRLF の折り返し
                    i++;
                    if (i + 1 < inner.Length && inner[i + 1] == '\n') i++;
                    while (i + 1 < inner.Length && inner[i + 1] is ' ' or '\t' or '\r' or '\n') i++;
                    break;
                default:
                    sb.Append(c);   // 未知のエスケープはそのまま残す
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// TOML / Unicode のスカラー値か。サロゲート（0xD800-0xDFFF）と 0x10FFFF 超は不正。
    /// TOML はサロゲートを <c>\u</c> で書くことも許さない。
    /// </summary>
    private static bool IsUnicodeScalar(long code) =>
        code >= 0 && code <= 0x10FFFF && !(code >= 0xD800 && code <= 0xDFFF);

    /// <summary>16 進数を読む。桁あふれで負にならないよう long で畳む（\U は 8 桁あり得る）。</summary>
    private static bool TryReadHex(string text, int start, int length, out long value)
    {
        value = 0;
        if (start < 0 || start + length > text.Length) return false;
        for (int i = 0; i < length; i++)
        {
            int digit = HexValue(text[start + i]);
            if (digit < 0) return false;
            value = (value << 4) | (uint)digit;
        }
        return true;
    }

    private static int HexValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };

    /// <summary>文字列配列をデコードする。配列の形でなければ false（既定値を壊さない）。</summary>
    private static bool TryParseStringArray(string raw, ref bool invalidEscape, out List<string> values)
    {
        values = new List<string>();
        if (!TryGetArrayInner(raw, out var inner)) return false;
        foreach (var part in SplitArrayItems(inner))
        {
            var item = part.Trim();
            if (item.Length == 0) continue;
            if (item[0] is '[' or '{') continue;   // 入れ子の配列・インラインテーブルは対象外
            var value = ParseString(item, ref invalidEscape);
            if (value.Length > 0) values.Add(value);
        }
        return true;
    }

    /// <summary>数値配列をデコードする。配列の形でなければ false（既定値を壊さない）。</summary>
    private static bool TryParseDoubleArray(string raw, out List<double> values)
    {
        values = new List<double>();
        if (!TryGetArrayInner(raw, out var inner)) return false;
        foreach (var part in SplitArrayItems(inner))
        {
            var item = part.Trim();
            if (item.Length == 0) continue;
            if (item[0] is '[' or '{') continue;
            if (ParseDouble(item, out var d)) values.Add(d);
        }
        return true;
    }

    private static bool TryGetArrayInner(string raw, out string inner)
    {
        inner = "";
        if (raw.Length < 2 || raw[0] != '[' || raw[^1] != ']') return false;
        inner = raw[1..^1];
        return true;
    }

    /// <summary>配列の中身をトップレベルのカンマで分割する（入れ子の配列・文字列内のカンマを尊重）。</summary>
    private static IEnumerable<string> SplitArrayItems(string inner)
    {
        int depth = 0;
        int start = 0;
        for (int i = 0; i < inner.Length; i++)
        {
            char c = inner[i];
            if (c == '"' || c == '\'')
            {
                int end = SkipString(inner, i);
                if (end > i) i = end - 1;
                continue;
            }
            if (c is '[' or '{') depth++;
            else if (c is ']' or '}') depth--;
            else if (c == ',' && depth == 0)
            {
                yield return inner[start..i];
                start = i + 1;
            }
        }
        if (start < inner.Length) yield return inner[start..];
    }

    /// <summary>文字列リテラルを読み飛ばし、次の位置を返す。</summary>
    private static int SkipString(string text, int start)
    {
        char quote = text[start];
        for (int i = start + 1; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\\' && quote == '"')
            {
                i++;
                continue;
            }
            if (c == quote) return i + 1;
        }
        return text.Length;
    }
}

/// <summary>settings.toml の 1 エントリ（セクション名・キー・値の生テキスト）。</summary>
internal readonly struct RustyfilesTomlEntry
{
    public RustyfilesTomlEntry(string section, string key, string raw)
    {
        Section = section;
        Key = key;
        Raw = raw;
    }

    /// <summary>所属セクション（トップレベルは空文字）。`[[name]]` は "arrays:" 接頭辞を付けて区別する。</summary>
    public string Section { get; }

    /// <summary>小文字化したキー名。</summary>
    public string Key { get; }

    /// <summary>値の生テキスト（クォート・角括弧を含む）。</summary>
    public string Raw { get; }
}

/// <summary>
/// settings.toml を「行」ではなく「文字列・配列の構造」で走査する簡易 TOML スキャナ。
/// 完全な TOML 実装ではなく、Rustyfiles が書き出す形式（フラットなキーと値、複数行配列、
/// [[...]] セクション、シングル/ダブルクォート文字列）を安全に読み切ることだけを目的とする。
/// </summary>
internal sealed class RustyfilesTomlScanner
{
    private readonly string _text;
    private readonly List<RustyfilesTomlEntry> _entries = new();
    private int _pos;

    public RustyfilesTomlScanner(string text) => _text = text ?? "";

    public IReadOnlyList<RustyfilesTomlEntry> Entries => _entries;

    /// <summary>
    /// 読み取り途中で切れている疑い（閉じていない配列・文字列、値の無いキー）を検出したか。
    /// Rustyfiles が settings.toml を書き込んでいる最中に読むと true になり得る。
    /// </summary>
    public bool IsTruncated { get; private set; }

    public void Scan()
    {
        // UTF-8 BOM が残っていることがあるので落とす
        if (!AtEnd && _text[_pos] == '\uFEFF') _pos++;

        string section = "";
        while (true)
        {
            SkipTrivia();
            if (AtEnd) break;

            if (Peek() == '[')
            {
                section = ReadHeader();
                continue;
            }
            ReadKeyValue(section);
        }
    }

    private bool AtEnd => _pos >= _text.Length;

    private char Peek(int offset = 0) =>
        _pos + offset < _text.Length ? _text[_pos + offset] : '\0';

    /// <summary>空白・改行・コメントを読み飛ばす。</summary>
    private void SkipTrivia()
    {
        while (!AtEnd)
        {
            char c = _text[_pos];
            if (c is ' ' or '\t' or '\r' or '\n')
            {
                _pos++;
                continue;
            }
            if (c == '#')
            {
                SkipToLineEnd();
                continue;
            }
            break;
        }
    }

    private void SkipToLineEnd()
    {
        while (!AtEnd && _text[_pos] != '\n') _pos++;
    }

    private void SkipInlineSpace()
    {
        while (!AtEnd && _text[_pos] is ' ' or '\t' or '\r') _pos++;
    }

    /// <summary>`[section]` / `[[array of tables]]` を読み、セクション名を返す。</summary>
    private string ReadHeader()
    {
        _pos++;   // '['
        bool arrayOfTables = false;
        if (!AtEnd && Peek() == '[')
        {
            arrayOfTables = true;
            _pos++;
        }

        var sb = new StringBuilder();
        bool closed = false;
        while (!AtEnd)
        {
            char c = _text[_pos];
            if (c == ']')
            {
                if (arrayOfTables)
                {
                    if (Peek(1) == ']')
                    {
                        _pos += 2;
                        closed = true;
                        break;
                    }
                    sb.Append(c);   // 単独の ']' は名前の一部として扱う
                    _pos++;
                    continue;
                }
                _pos++;
                closed = true;
                break;
            }
            if (c is '\n' or '#') break;
            sb.Append(c);
            _pos++;
        }

        if (!closed)
        {
            IsTruncated = true;
            SkipToLineEnd();
        }

        var name = sb.ToString().Trim().ToLowerInvariant();
        return arrayOfTables ? "arrays:" + name : name;
    }

    private void ReadKeyValue(string section)
    {
        int keyStart = _pos;
        while (!AtEnd)
        {
            char c = _text[_pos];
            if (c is '=' or '\n' or '#') break;
            _pos++;
        }

        if (AtEnd || Peek() != '=')
        {
            // 区切りの無い行は書き込み途中か壊れた行。既定値へは落とさず失敗扱いにする
            IsTruncated = true;
            SkipToLineEnd();
            return;
        }

        var key = NormalizeKey(_text[keyStart.._pos]);
        _pos++;   // '='
        string raw = ReadValue(out bool hasValue);
        if (key.Length == 0 || !hasValue) IsTruncated = true;
        _entries.Add(new RustyfilesTomlEntry(section, key, raw));
    }

    private static string NormalizeKey(string key)
    {
        var trimmed = key.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
            return trimmed[1..^1].Trim().ToLowerInvariant();
        if (trimmed.Length >= 2 && trimmed[0] == '\'' && trimmed[^1] == '\'')
            return trimmed[1..^1].Trim().ToLowerInvariant();
        return trimmed.ToLowerInvariant();
    }

    /// <summary>値を 1 つ読み、生テキストを返す。hasValue=false は値が無い＝途切れの疑い。</summary>
    private string ReadValue(out bool hasValue)
    {
        SkipInlineSpace();
        if (AtEnd)
        {
            hasValue = false;
            return "";
        }

        char c = Peek();
        if (c is '\n' or '\r' or '#')
        {
            hasValue = false;
            return "";
        }

        hasValue = true;
        if (c == '"') return Peek(1) == '"' && Peek(2) == '"' ? ReadMultilineString('"') : ReadQuoted('"');
        if (c == '\'') return Peek(1) == '\'' && Peek(2) == '\'' ? ReadMultilineString('\'') : ReadQuoted('\'');
        if (c == '[') return ReadArray();
        if (c == '{') return ReadInlineTable();

        // 裸の値（数値・真偽値・日付など）
        int start = _pos;
        while (!AtEnd && _text[_pos] is not ('\n' or '\r' or '#')) _pos++;
        var bare = _text[start.._pos].Trim();
        if (bare.Length == 0) hasValue = false;
        return bare;
    }

    /// <summary>単一行のクォート文字列を読む（終端が無ければ途切れ扱い）。</summary>
    private string ReadQuoted(char quote)
    {
        int start = _pos;
        _pos++;   // 開きクォート
        while (!AtEnd)
        {
            char c = _text[_pos];
            if (c == '\\' && quote == '"')
            {
                _pos += 2;
                continue;
            }
            if (c == '\n')
            {
                // 単一行文字列の途中で改行＝閉じ忘れ
                IsTruncated = true;
                break;
            }
            if (c == quote)
            {
                _pos++;
                return _text[start.._pos];
            }
            _pos++;
        }

        IsTruncated = true;
        _pos = Math.Min(_pos, _text.Length);
        return _text[start.._pos];
    }

    /// <summary>複数行のクォート文字列を読む（終端が無ければ途切れ扱い）。</summary>
    private string ReadMultilineString(char quote)
    {
        int start = _pos;
        _pos += 3;   // 開きの 3 クォート
        while (!AtEnd)
        {
            char c = _text[_pos];
            if (c == '\\' && quote == '"')
            {
                _pos += 2;
                continue;
            }
            if (c == quote && Peek(1) == quote && Peek(2) == quote)
            {
                _pos += 3;
                return _text[start.._pos];
            }
            _pos++;
        }

        IsTruncated = true;
        _pos = Math.Min(_pos, _text.Length);
        return _text[start.._pos];
    }

    /// <summary>配列を読み、コメントを除いた生テキスト（角括弧込み）を返す。</summary>
    private string ReadArray()
    {
        var sb = new StringBuilder();
        sb.Append('[');
        _pos++;
        int depth = 1;
        while (!AtEnd)
        {
            char c = _text[_pos];
            if (c == '#')
            {
                SkipToLineEnd();
                sb.Append(' ');
                continue;
            }
            if (c is '"' or '\'')
            {
                sb.Append(ReadNestedString(c));
                continue;
            }
            if (c is '[' or '{') depth++;
            else if (c is ']' or '}')
            {
                depth--;
                if (depth == 0)
                {
                    sb.Append(c);
                    _pos++;
                    return sb.ToString();
                }
            }
            sb.Append(c);
            _pos++;
        }

        IsTruncated = true;
        return sb.ToString();
    }

    /// <summary>インラインテーブルを読む（中身は解釈せず生テキストのまま返す）。</summary>
    private string ReadInlineTable()
    {
        var sb = new StringBuilder();
        sb.Append('{');
        _pos++;   // '{'
        int depth = 1;
        while (!AtEnd)
        {
            char c = _text[_pos];
            if (c == '"' || c == '\'')
            {
                sb.Append(ReadNestedString(c));
                continue;
            }
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                {
                    _pos++;
                    sb.Append('}');
                    return sb.ToString();
                }
            }
            sb.Append(c);
            _pos++;
        }

        IsTruncated = true;
        return sb.ToString();
    }

    private string ReadNestedString(char quote) =>
        Peek(1) == quote && Peek(2) == quote ? ReadMultilineString(quote) : ReadQuoted(quote);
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

/// <summary>
/// Rustyfiles の tags.json ルート構造（TagStore）。
/// Rustyfiles はこのファイルを起動時に作らず、最初にタグを付けたときに作る。
/// そのため「ファイルが無い」ことは「タグ定義が 1 件も無い」を意味し、既定タグを補ってはいけない。
/// </summary>
public sealed class RustyfilesTagStore
{
    [JsonPropertyName("defs")]
    public List<RustyfilesTagDef> Defs { get; set; } = new();

    [JsonPropertyName("items")]
    public List<RustyfilesTaggedItem> Items { get; set; } = new();

    [JsonPropertyName("next_id")]
    public int NextId { get; set; } = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>タグ定義が 1 件も無い状態のストア（next_id は 1）。</summary>
    public static RustyfilesTagStore Empty() => new()
    {
        Defs = new(),
        Items = new(),
        NextId = 1,
    };

    /// <summary>
    /// このストアの深い複製を返す（copy-on-write 用）。<c>Defs</c> / <c>Items</c> と、
    /// 各 item の <c>Tags</c> リストまで複製するので、複製を書き換えても元のインスタンスは変わらない。
    /// RustyfilesBridge が公開したインスタンス（<c>LoadTags</c> の戻り値）はキャッシュと共有されており
    /// 別スレッドが読んでいるため、変更は必ずこの複製に対して行う。
    /// </summary>
    public RustyfilesTagStore Clone() => new()
    {
        Defs = Defs.Where(d => d is not null)
            .Select(d => new RustyfilesTagDef { Id = d.Id, Name = d.Name, Color = d.Color })
            .ToList(),
        Items = Items.Where(i => i is not null)
            .Select(i => new RustyfilesTaggedItem
            {
                Path = i.Path,
                // Tags は省略・null もあり得るので、複製側では必ず書き込み可能なリストにする
                Tags = i.Tags is null ? new List<int>() : new List<int>(i.Tags),
            })
            .ToList(),
        NextId = NextId,
    };

    /// <summary>
    /// 次に使うタグ ID（既存の最大 id + 1、定義が無ければ 1）。
    /// 最大 id が <see cref="int.MaxValue"/> のときは加算せず <see cref="int.MaxValue"/> を返す
    /// （int で +1 すると 2147483648 が -2147483648 へ回り込み、next_id が負になる）。
    /// </summary>
    public int NextTagId()
    {
        // 計算は long で行い、上限へクランプする
        long max = 0;
        foreach (var def in Defs)
        {
            if (def is null) continue;
            if (def.Id > max) max = def.Id;
        }
        return max >= int.MaxValue ? int.MaxValue : (int)max + 1;
    }

    /// <summary>
    /// next_id を「既存の最大 id + 1」に揃える（上限は <see cref="int.MaxValue"/>）。
    /// Rustyfiles は next_id を検証するため、ずれた値を書き戻さないよう保存・読み込みの両方で正規化する。
    /// </summary>
    public void NormalizeNextId() => NextId = NextTagId();

    /// <summary>まだ使っていないタグ id が残っているか（最大 id が int.MaxValue なら残っていない）。</summary>
    public bool HasAvailableTagId()
    {
        foreach (var def in Defs)
        {
            if (def is not null && def.Id == int.MaxValue) return false;
        }
        return true;
    }

    /// <summary>JSON を解析してストアを返す（解析できなければ空のストア）。</summary>
    public static RustyfilesTagStore ParseJson(string json) =>
        TryParseJson(json, out var store, out _) ? store : Empty();

    /// <summary>
    /// tags.json を解析する。JSON として読めない、または必須構造（オブジェクト・defs / items 配列・
    /// 各 item の path（文字列）と tags（整数配列）・整数の id・正しい UTF-16 の文字列）を満たさない
    /// ときは false を返す。defs / items / path / tags の<b>欠落</b>も「読めないファイル」として扱う
    /// （他アプリが書き込み途中の内容を掴んだときに、欠落を「空」と解釈して全体を書き戻さないため）。
    /// 呼び出し側は書き込みを中止してユーザーのタグを守ること（<c>next_id</c> は必須としない）。
    /// <para>
    /// 型の合わない値を黙って捨てるとタグを失う（例: <c>tags: [1, "2"]</c> の <c>"2"</c>）ため、
    /// 読み飛ばさず「読めないファイル」として失敗させる。失敗理由は「どの項目が不正か」を
    /// 1 行で返す（呼び出し側がそのままログに残す）。
    /// </para>
    /// </summary>
    internal static bool TryParseJson(string json, out RustyfilesTagStore store, out string? failure)
    {
        store = Empty();
        failure = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            failure = "内容が空です（書き込み途中の可能性）";
            return false;
        }

        JsonDocument document;
        try
        {
            // Rustyfiles が書き出す形式は素直な JSON だが、末尾カンマとコメントだけは寛容に読む
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException ex)
        {
            failure = $"JSON として解析できません: {ex.Message}";
            return false;
        }

        using (document)
        {
            try
            {
                return TryParseRoot(document.RootElement, out store, out failure);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException)
            {
                // 想定外の形（数値の精度など）でも例外を UI へ漏らさず「読めないファイル」にする
                store = Empty();
                failure = $"tags.json の構造を読み取れません: {ex.Message}";
                return false;
            }
        }
    }

    /// <summary>ルート要素からストアを組み立てる。失敗理由は 1 行（どの項目が不正かを含む）で返す。</summary>
    private static bool TryParseRoot(JsonElement root, out RustyfilesTagStore store, out string? failure)
    {
        store = Empty();
        failure = null;
        if (root.ValueKind != JsonValueKind.Object)
        {
            failure = "ルートがオブジェクトではありません";
            return false;
        }

        // defs / items は必須。他アプリが書き込み途中の内容を掴んだときに、欠落を「空」と解釈して
        // 全体を空ストアとして書き戻すとタグが消える。欠落は「読めないファイル」＝読み取り専用にする
        if (!TryGetProperty(root, "defs", out var defsElement))
        {
            failure = "defs がありません（書き込み途中の可能性）";
            return false;
        }
        if (defsElement.ValueKind != JsonValueKind.Array)
        {
            failure = "defs が配列ではありません";
            return false;
        }

        var defs = new List<RustyfilesTagDef>();
        var ids = new HashSet<int>();
        {
            foreach (var element in defsElement.EnumerateArray())
            {
                var index = defs.Count;
                if (element.ValueKind != JsonValueKind.Object)
                {
                    failure = $"defs[{index}] がオブジェクトではありません";
                    return false;
                }
                if (!TryGetProperty(element, "id", out var idElement)
                    || idElement.ValueKind != JsonValueKind.Number
                    || !idElement.TryGetInt32(out int id))
                {
                    failure = $"defs[{index}] に整数の id がありません";
                    return false;
                }
                if (!ids.Add(id))
                {
                    failure = $"defs[{index}] の id が重複しています（{id}）";
                    return false;
                }
                if (!IsOptionalString(element, "name") || !IsOptionalString(element, "color"))
                {
                    failure = $"defs[{index}]（id={id}）の name / color が文字列ではありません";
                    return false;
                }

                // 名前は UI 言語ごとに変わる（日本語 UI なら「赤」等）。書かれている名前をそのまま保持する
                var name = ReadString(element, "name", out var invalidName) ?? "";
                var written = ReadString(element, "color", out var invalidColor);
                var color = written is { Length: > 0 } ? written : "#888888";
                if (invalidName || invalidColor || HasLoneSurrogate(name) || HasLoneSurrogate(color))
                {
                    // 孤立サロゲートは System.Text.Json が書き出せず（保存時に例外）、
                    // 上書きするとタグを失う。ここで「読めないファイル」として止める
                    failure = $"defs[{index}]（id={id}）の name / color に孤立サロゲート（不正な UTF-16）が含まれています";
                    return false;
                }

                defs.Add(new RustyfilesTagDef { Id = id, Name = name, Color = color });
            }
        }

        // items も必須（欠落を空と解釈して書き戻すと、他アプリが書いたタグを消す）
        if (!TryGetProperty(root, "items", out var itemsElement))
        {
            failure = "items がありません（書き込み途中の可能性）";
            return false;
        }
        if (itemsElement.ValueKind != JsonValueKind.Array)
        {
            failure = "items が配列ではありません";
            return false;
        }

        var items = new List<RustyfilesTaggedItem>();
        {
            foreach (var element in itemsElement.EnumerateArray())
            {
                var index = items.Count;
                if (element.ValueKind != JsonValueKind.Object)
                {
                    failure = $"items[{index}] がオブジェクトではありません";
                    return false;
                }
                // path / tags は各 item でも必須。欠落したまま書き戻すと、そのパスのタグを失う
                if (!TryGetProperty(element, "path", out var pathElement))
                {
                    failure = $"items[{index}] に path がありません（書き込み途中の可能性）";
                    return false;
                }
                if (pathElement.ValueKind != JsonValueKind.String)
                {
                    failure = $"items[{index}] の path が文字列ではありません";
                    return false;
                }

                var path = ReadString(element, "path", out var invalidPath) ?? "";
                if (invalidPath || HasLoneSurrogate(path))
                {
                    failure = $"items[{index}] の path に孤立サロゲート（不正な UTF-16）が含まれています";
                    return false;
                }

                if (!TryGetProperty(element, "tags", out var tagsElement))
                {
                    failure = $"items[{index}] に tags がありません（書き込み途中の可能性）";
                    return false;
                }

                var tagged = new RustyfilesTaggedItem { Path = path, Tags = new List<int>() };
                if (tagsElement.ValueKind != JsonValueKind.Array)
                {
                    failure = $"items[{index}] の tags が配列ではありません";
                    return false;
                }
                foreach (var tagElement in tagsElement.EnumerateArray())
                {
                    // 非整数を黙って捨てると、そのタグは表示されず解除もできなくなる。
                    // 読み飛ばさず「読めないファイル」として読み取り専用にする（タグを失わない）
                    if (tagElement.ValueKind != JsonValueKind.Number || !tagElement.TryGetInt32(out int tagId))
                    {
                        failure = $"items[{index}] の tags に整数でない値があります";
                        return false;
                    }
                    tagged.Tags.Add(tagId);
                }
                items.Add(tagged);
            }
        }

        // 同じパスの item が複数あると、索引（先頭優先）と SetTag（先頭のみ）で見えるタグが食い違う。
        // 読み込み時に 1 件へ統合し、タグ id の和集合を持たせる（データを失わない）
        store = new RustyfilesTagStore { Defs = defs, Items = MergeDuplicateItems(items) };
        // next_id は書かれている値に依存せず、常に「既存の最大 id + 1」へ揃える
        store.NormalizeNextId();
        return true;
    }

    /// <summary>
    /// 同じ <see cref="TagPath.Key"/> を持つ item を先頭の 1 件へ統合する。
    /// パス文字列は先頭のもの、タグ id は初出順の和集合、という規則にして
    /// <see cref="GetTagsForPath"/> / <see cref="GetPathsForTag"/> / <see cref="SetTag"/> / 索引を一致させる。
    /// 空パスは「タグの対象外」なので統合しない。
    /// </summary>
    private static List<RustyfilesTaggedItem> MergeDuplicateItems(List<RustyfilesTaggedItem> items)
    {
        var merged = new List<RustyfilesTaggedItem>(items.Count);
        var byKey = new Dictionary<string, RustyfilesTaggedItem>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var key = TagPath.Key(item.Path);
            if (key.Length == 0)
            {
                merged.Add(item);
                continue;
            }
            if (!byKey.TryGetValue(key, out var first))
            {
                byKey[key] = item;
                merged.Add(item);
                continue;
            }
            if (item.Tags is null) continue;
            foreach (var id in item.Tags)
            {
                if (!first.Tags.Contains(id)) first.Tags.Add(id);
            }
        }
        return merged;
    }

    /// <summary>プロパティ名の大小を無視して値を取り出す（Rustyfiles 側の書式変更に耐える）。</summary>
    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value)) return true;
        foreach (var property in element.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            value = property.Value;
            return true;
        }
        value = default;
        return false;
    }

    /// <summary>
    /// 文字列プロパティを読む（無い・文字列でないときは null）。
    /// <paramref name="invalidUtf16"/> は、孤立サロゲートのため JSON から文字列として取り出せなかったときに立てる
    /// （<see cref="JsonElement.GetString"/> は例外を投げるため、項目ごとの理由を返せるようにする）。
    /// </summary>
    private static string? ReadString(JsonElement element, string name, out bool invalidUtf16)
    {
        invalidUtf16 = false;
        if (!TryGetProperty(element, name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            // 孤立サロゲートを含む文字列
            invalidUtf16 = true;
            return null;
        }
    }

    /// <summary>省略は許すが、あるのに文字列でないものは構造の破損として扱う。</summary>
    private static bool IsOptionalString(JsonElement element, string name) =>
        !TryGetProperty(element, name, out var value) || value.ValueKind == JsonValueKind.String;

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>
    /// このストアに、UTF-8 / JSON として書き出せない文字列（孤立サロゲート）が含まれるか。
    /// 読み込み時に弾いているが、呼び出し側が直接組み立てた場合の保険。
    /// </summary>
    internal bool HasUnwritableText()
    {
        foreach (var def in Defs)
        {
            if (def is null) continue;
            if (HasLoneSurrogate(def.Name) || HasLoneSurrogate(def.Color)) return true;
        }
        foreach (var item in Items)
        {
            if (item is null) continue;
            if (HasLoneSurrogate(item.Path)) return true;
        }
        return false;
    }

    /// <summary>
    /// JSON への直列化を試みる。孤立サロゲートなど書けない内容のときは例外を投げず false を返す
    /// （保存経路は false を「保存失敗」として扱い、既存のファイルを 1 バイトも変えない）。
    /// </summary>
    public bool TryToJson([NotNullWhen(true)] out string? json)
    {
        json = null;
        if (HasUnwritableText()) return false;
        try
        {
            json = JsonSerializer.Serialize(this, JsonOptions);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // エンコーダが書けない文字（孤立サロゲート等）を検出したとき
            return false;
        }
    }

    /// <summary>
    /// 孤立サロゲート（不正な UTF-16）を含むか。正しいサロゲートペアは含まない扱い。
    /// System.Text.Json は孤立サロゲートを含む文字列を書き出せず例外になるため、読み書きの両方で使う。
    /// </summary>
    internal static bool HasLoneSurrogate(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1])) return true;
                i++;   // 正しいペアはまとめて飛ばす
            }
            else if (char.IsLowSurrogate(c))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 指定パスに一致する item を返す（重複 Key は最初の 1 件を優先）。
    /// 空パスは「タグの対象外」として一致させない。
    /// </summary>
    private RustyfilesTaggedItem? FindItem(string key)
    {
        if (key.Length == 0) return null;
        foreach (var item in Items)
        {
            if (item is null) continue;
            if (string.Equals(TagPath.Key(item.Path), key, StringComparison.Ordinal)) return item;
        }
        return null;
    }

    /// <summary>
    /// 指定パスに付いているタグ定義を返す。
    /// パスは <see cref="TagPath.Key"/> で照合するので、大文字小文字・<c>\\?\</c> 接頭辞・
    /// 末尾の区切りの違いで取りこぼさない。
    /// </summary>
    public List<RustyfilesTagDef> GetTagsForPath(string path)
    {
        var item = FindItem(TagPath.Key(path));
        if (item is null || item.Tags is not { Count: > 0 }) return new();
        // 読み込み時に id の重複は弾いているが、呼び出し側が直接 Defs を組み立てても落ちないようにする
        var map = Defs.GroupBy(d => d.Id).ToDictionary(g => g.Key, g => g.First());
        var list = new List<RustyfilesTagDef>();
        foreach (var id in item.Tags)
        {
            if (map.TryGetValue(id, out var def)) list.Add(def);
        }
        return list;
    }

    /// <summary>
    /// 指定タグ ID が付いているファイルパス一覧を返す。
    /// 同じファイルが表記違いで複数登録されていても 1 件にまとめ、
    /// 返すのは保存されているパス文字列（ファイル操作にそのまま使える）。
    /// </summary>
    public List<string> GetPathsForTag(int tagId)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Items)
        {
            if (item is null || string.IsNullOrEmpty(item.Path)) continue;
            if (item.Tags is null || !item.Tags.Contains(tagId)) continue;
            if (seen.Add(TagPath.Key(item.Path))) paths.Add(item.Path);
        }
        return paths;
    }

    /// <summary>
    /// 指定パスにタグを付与／解除する。
    /// 照合は <see cref="TagPath.Key"/> なので、表記が違っても同じファイルとして扱う。
    /// 新規に追加するときだけ <see cref="TagPath.Canonicalize"/> したパスを保存し、
    /// 既存 item の Path は書き換えない（他のタグの付け外しで表記が変わらない）。
    /// </summary>
    public bool SetTag(string path, int tagId, bool assign)
    {
        var key = TagPath.Key(path);
        // 空パスは照合も追加もしない（壊れた item を増やさない）
        if (key.Length == 0) return false;

        var item = FindItem(key);
        if (assign)
        {
            if (item is null)
            {
                Items.Add(new RustyfilesTaggedItem
                {
                    Path = TagPath.Canonicalize(path),
                    Tags = new List<int> { tagId },
                });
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

    /// <summary>
    /// 新しいタグ定義を追加する。id は既存の最大 +1（定義が無ければ 1）で、
    /// next_id もその直後へ揃える（Rustyfiles の next_id 検証に合わせる）。
    /// <para>
    /// 既存の最大 id が <see cref="int.MaxValue"/> に達していて新しい id が無いときは、
    /// 壊れた id（負値）を書かずに null を返す。呼び出し側は「タグを作成できませんでした」として扱うこと。
    /// </para>
    /// </summary>
    public RustyfilesTagDef? AddTagDef(string name, string color)
    {
        // 追加できる id が無い。ここで NextTagId() をそのまま使うと int.MaxValue + 1 が負へ回り込む
        if (!HasAvailableTagId()) return null;

        var id = NextTagId();
        var def = new RustyfilesTagDef { Id = id, Name = name.Trim(), Color = color };
        Defs.Add(def);
        // id が int.MaxValue のときは +1 できない（next_id を負にしない）
        NextId = id >= int.MaxValue ? int.MaxValue : id + 1;
        return def;
    }
}
