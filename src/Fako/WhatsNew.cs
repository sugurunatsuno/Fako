namespace Fako;

/// <summary>
/// 変更履歴（What's New）を表示するかどうかの判定と、LastSeenVersion（水位）の更新。
/// App や UI に依存しない純粋関数に分離してある（tests/Fako.Tests/WhatsNewTests.cs 参照）。
/// </summary>
internal static class WhatsNew
{
    /// <summary>
    /// 変更履歴ウィンドウを表示すべきかどうか。
    /// ・初回インストール（config.json がまだ無い）では表示しない
    /// ・本機能導入前からのユーザー（設定はあるが記録が null）には、導入版の初回起動で一度表示する
    /// ・記録より新しいバージョンのときだけ表示する（同バージョン・ダウングレードでは表示しない）
    /// ・破損・空白の記録は比較できないので表示しない（水位の修復は <see cref="NextLastSeen"/> が行う）
    /// </summary>
    public static bool ShouldShow(string? lastSeen, string current, bool configExisted)
    {
        if (!configExisted) return false; // 初回インストールでは表示しない
        if (!Version.TryParse(current, out var currentVersion)) return false;
        if (lastSeen is null) return true; // 導入前からのユーザー（記録が未だ無い）には一度表示する
        if (!Version.TryParse(lastSeen, out var last)) return false; // 破損・空白の記録は比較しない
        return currentVersion > last;
    }

    /// <summary>
    /// 設定に書き戻す LastSeenVersion（水位）。
    /// 記録より新しいバージョンのときだけ水位を上げる。ダウングレードでは下げないので、
    /// 再びバージョンを上げたときに同じ内容を重複表示しない。
    /// 未記録（null）・破損・空白の値は現在値で上書きして修復する。
    /// 現在値が解析できない場合は何もせず lastSeen をそのまま返す。
    /// </summary>
    public static string? NextLastSeen(string? lastSeen, string current)
    {
        if (!Version.TryParse(current, out var currentVersion)) return lastSeen;
        if (Version.TryParse(lastSeen, out var last) && last >= currentVersion) return lastSeen;
        return current;
    }
}
