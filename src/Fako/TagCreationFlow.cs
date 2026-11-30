using Fako.Interop;
using Fako.Models;

namespace Fako;

/// <summary>
/// タグ作成（<see cref="TagPickerWindow"/> の「新しいタグ」）の結果。
/// UI に依存しない値だけを持ち、ダイアログはこれを見て表示だけを決める。
/// <para>
/// 重要なのは <see cref="Succeeded"/> の定義で、成功として扱うのは
/// <see cref="TagsUpdateOutcome.Saved"/> と <see cref="TagsUpdateOutcome.Unchanged"/> だけ。
/// <see cref="TagsUpdateOutcome.Conflict"/>（外部が更新した）と <see cref="TagsUpdateOutcome.Failed"/>
/// （読めない・書けない）は<b>必ず失敗</b>として扱い、成功したかのように一覧を更新しない。
/// </para>
/// </summary>
internal sealed class TagCreationResult
{
    /// <summary>保存の結果。</summary>
    internal required TagsUpdateOutcome Outcome { get; init; }

    /// <summary>作成したタグ定義（作成できたときだけ非 null）。</summary>
    internal RustyfilesTagDef? Created { get; init; }

    /// <summary>同名のタグが既にあったときの id（作成せずそのタグを選ぶ）。</summary>
    internal int? ExistingId { get; init; }

    /// <summary>タグ ID の上限（<see cref="int.MaxValue"/>）に達していて作成できなかった。</summary>
    internal bool NoIdLeft { get; init; }

    /// <summary>保存できたか。<b>Saved / Unchanged 以外は成功扱いにしない</b>。</summary>
    internal bool Succeeded => Outcome is TagsUpdateOutcome.Saved or TagsUpdateOutcome.Unchanged;

    /// <summary>ダイアログに出す文言。知らせることが無ければ null。</summary>
    internal string? Message => NoIdLeft
        ? "タグ ID の上限に達しているため、これ以上タグを作成できません。"
        : Outcome switch
        {
            TagsUpdateOutcome.Conflict =>
                "保存できませんでした（他のアプリが更新した可能性があります）。もう一度お試しください。",
            TagsUpdateOutcome.Failed =>
                "保存できませんでした（tags.json を読み書きできませんでした）。既存のタグを消さないよう、書き込みを中止しました。",
            _ => null,
        };
}

/// <summary>
/// タグ作成の手順（ロック内で最新の tags.json を読み直してから定義を追加する）を、
/// ウィンドウから切り離して置く。書き込み関数を差し替えられるので、競合（Conflict）を
/// 成功扱いしないことをテストから同じ経路で検証できる。
/// </summary>
internal static class TagCreationFlow
{
    /// <summary>
    /// タグストアの更新関数。<see cref="RustyfilesBridge.UpdateTagsWithOutcome{T}"/> と
    /// 同じ契約（out 引数のため <see cref="Func{T1, T2}"/> では表せない）。
    /// </summary>
    internal delegate TagsUpdateOutcome TagsUpdater<T>(
        Func<RustyfilesTagStore, (bool Changed, T Result)> mutate,
        out T result);

    /// <summary>
    /// <paramref name="name"/> のタグを作成する。同名のタグがあれば作成せずその id を返す。
    /// 保存できなかった場合は <see cref="TagCreationResult.Succeeded"/> が false になる
    /// （既存のタグは保護されている）。
    /// </summary>
    /// <param name="name">作成するタグ名（呼び出し側で Trim 済みのもの）。</param>
    /// <param name="colorFor">既存のタグ定義数から新しいタグの色を決める。</param>
    /// <param name="update">更新関数（省略時は <see cref="RustyfilesBridge"/> の実装＝テスト用に差し替え可能）。</param>
    internal static TagCreationResult Create(
        string name,
        Func<int, string> colorFor,
        TagsUpdater<RustyfilesTagDef?>? update = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(colorFor);

        int? existingId = null;
        bool noIdLeft = false;

        // タグの作成も操作ベースの更新にする。ロック内で最新の tags.json を読み直してから
        // 追加するので、別ウィンドウや Rustyfiles が同時に増やしたタグ（定義・付与）を打ち消さない。
        // 公開中のストア（一覧の列挙が読んでいる）は書き換えない。
        var updater = update ?? RustyfilesBridge.UpdateTagsWithOutcome<RustyfilesTagDef?>;
        var outcome = updater(
            store =>
            {
                var duplicate = store.Defs.FirstOrDefault(d =>
                    string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
                if (duplicate is not null)
                {
                    // 同名のタグが既にある（別経路で同時に作られた場合も含む）。作成せずそのタグを選ぶ
                    existingId = duplicate.Id;
                    return (false, null);
                }
                var added = store.AddTagDef(name, colorFor(store.Defs.Count));
                if (added is null)
                {
                    // 既存の最大 id が int.MaxValue に達していて、壊れていない id を作れない
                    noIdLeft = true;
                    return (false, null);
                }
                return (true, added);
            },
            out var created);

        return new TagCreationResult
        {
            Outcome = outcome,
            Created = created,
            ExistingId = existingId,
            NoIdLeft = noIdLeft,
        };
    }
}
