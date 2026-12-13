using AcFunDanmu.Enums;
using Xunit;

namespace AcFunDanmu.Tests;

/// <summary>
/// Guards the IM command literals against the values AcFun's own ImSdk bundle actually sends.
/// </summary>
/// <remarks>
/// The literals below were extracted from the vendor bundle
/// (<c>AcFunDanmu/protos/ImSdk.eb6e95.js</c>), whose enum block reads
/// <c>e.PushMessage="Push.Message", e.PushSession="Push.Sesssion", …</c>. The three-s spelling of
/// <c>Push.Sesssion</c> is the server's, not a typo to fix: a one-letter difference meant the push case could
/// never match.
/// </remarks>
public sealed class ImCommandConstantsTests
{
    [Theory]
    [InlineData(ImEnums.PUSH_MESSAGE, "Push.Message")]
    [InlineData(ImEnums.PUSH_CHANNEL_MESSAGE, "Push.Channel.Message")]
    [InlineData(ImEnums.PUSH_GROUP_MESSAGE, "Push.Group.Message")]
    [InlineData(ImEnums.PUSH_SYNC_SESSION, "Push.SyncSession")]
    [InlineData(ImEnums.DATA_UPDATE, "Push.DataUpdate")]
    [InlineData(ImEnums.PUSH_CHANNEL_BASIC_INFO, "Push.Channel.BasicInfo.Changed")]
    [InlineData(ImEnums.PUSH_PASS_THROUGH, "Push.Message.PassThrough")]
    [InlineData(ImEnums.PUSH_SESSION, "Push.Sesssion")]
    public void ImPushCommandMatchesTheVendorLiteral(string actual, string expected)
    {
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void PushSessionKeepsTheServersThreeLetterSSpelling()
    {
        // Deliberately asserting the odd spelling so a future "typo fix" cannot silently reintroduce the bug.
        Assert.Equal("Push.Sesssion", ImEnums.PUSH_SESSION);
        Assert.NotEqual("Push.Session", ImEnums.PUSH_SESSION);
    }

    [Fact]
    public void LiveCommandsMatchTheVendorLiterals()
    {
        Assert.Equal("Basic.Register", Command.REGISTER);
        Assert.Equal("Basic.KeepAlive", Command.KEEP_ALIVE);
        Assert.Equal("Push.ZtLiveInteractive.Message", Command.PUSH_MESSAGE);
        Assert.Equal("Global.ZtLiveInteractive.CsCmd", Command.GLOBAL_COMMAND);
    }
}
