using Xunit;

namespace Fako.Tests;

/// <summary>変更履歴（What's New）の表示判定と LastSeenVersion（水位）の更新。</summary>
public class WhatsNewTests
{
    [Fact]
    public void ShouldShow_FirstInstall_DoesNotShow()
    {
        // config.json がまだ無い（LastSeenVersion も null）＝初回インストールでは表示しない
        Assert.False(WhatsNew.ShouldShow(null, "1.4.0", configExisted: false));
    }

    [Fact]
    public void ShouldShow_ExistingUserWithoutRecord_Shows()
    {
        // 本機能導入前からのユーザー（設定はあるが LastSeenVersion が null）には一度表示する
        Assert.True(WhatsNew.ShouldShow(null, "1.4.0", configExisted: true));
    }

    [Theory]
    [InlineData("1.4.0")]
    [InlineData("1.4.0.0")]
    public void ShouldShow_SameVersion_DoesNotShow(string lastSeen)
    {
        Assert.False(WhatsNew.ShouldShow(lastSeen, "1.4.0", configExisted: true));
    }

    [Fact]
    public void ShouldShow_Downgrade_DoesNotShow()
    {
        Assert.False(WhatsNew.ShouldShow("1.4.0", "1.3.1", configExisted: true));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1.4.x")]
    [InlineData("garbage")]
    public void ShouldShow_CorruptedRecord_DoesNotShow(string lastSeen)
    {
        // 破損・空白の記録は比較できないので表示しない（null は導入前ユーザーとして扱う）
        Assert.False(WhatsNew.ShouldShow(lastSeen, "1.4.0", configExisted: true));
    }

    [Theory]
    [InlineData("1.3.1", "1.4.0")]
    [InlineData("1.3.9", "1.4.0")]
    [InlineData("0.9.0", "1.0.0")]
    public void ShouldShow_NewerVersion_Shows(string lastSeen, string current)
    {
        Assert.True(WhatsNew.ShouldShow(lastSeen, current, configExisted: true));
    }

    [Fact]
    public void ShouldShow_UnparsableCurrent_DoesNotShow()
    {
        Assert.False(WhatsNew.ShouldShow("1.3.1", "not-a-version", configExisted: true));
    }

    [Fact]
    public void NextLastSeen_NewerVersion_RecordsCurrent()
    {
        Assert.Equal("1.4.0", WhatsNew.NextLastSeen("1.3.1", "1.4.0"));
    }

    [Fact]
    public void NextLastSeen_Downgrade_KeepsHigherRecord()
    {
        // ダウングレードでは水位を下げない（再アップグレード時に重複表示しないため）
        Assert.Equal("1.4.0", WhatsNew.NextLastSeen("1.4.0", "1.3.1"));
    }

    [Fact]
    public void NextLastSeen_SameVersion_ReturnsAsIs()
    {
        Assert.Equal("1.4.0", WhatsNew.NextLastSeen("1.4.0", "1.4.0"));
    }

    [Theory]
    [InlineData(null, "1.4.0")]
    [InlineData("", "1.4.0")]
    [InlineData("   ", "1.4.0")]
    [InlineData("garbage", "1.4.0")]
    public void NextLastSeen_MissingOrCorrupted_RepairsWithCurrent(string? lastSeen, string current)
    {
        Assert.Equal(current, WhatsNew.NextLastSeen(lastSeen, current));
    }

    [Fact]
    public void NextLastSeen_UnparsableCurrent_DoesNotTouchRecord()
    {
        Assert.Equal("1.3.1", WhatsNew.NextLastSeen("1.3.1", "not-a-version"));
    }
}
