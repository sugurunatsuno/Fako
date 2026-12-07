using System.IO;
using Fako.Remote;
using Xunit;

namespace Fako.Tests;

public class RemotePerfTests
{
    [Theory]
    [InlineData("", "_")]
    [InlineData(". . ", "_")]
    [InlineData("..hidden", "..hidden")]
    [InlineData(" report . name .  ", " report . name")]
    [InlineData("請求書😀:控え? .", "請求書😀_控え_")]
    [InlineData("x.\0", "x._")]
    [InlineData("a_b.txt", "a_b.txt")]
    public void SafeName_PreservesOriginalNamingRules(string name, string expected) =>
        Assert.Equal(expected, RemoteSession.SafeName(name));

    [Fact]
    public void SafeName_ReplacesEachInvalidCharacterWithoutCollapsingAdjacentOnes()
    {
        var invalid = Path.GetInvalidFileNameChars();
        Assert.Equal($"a{new string('_', invalid.Length)}z", RemoteSession.SafeName($"a{new string(invalid)}z"));
    }
}
