using System.Text.Json;
using FluentAssertions;
using OpenMono.Acp;
using OpenMono.Config;
using OpenMono.Session;

namespace OpenMono.Tests.Session;

/// <summary>
/// Harness-injected steering messages are model context, not chat: the history projection
/// (what an editor replays on reload) must skip them, flagged or legacy.
/// </summary>
public class InternalNoticeProjectionTests
{
    // Verbatim shape written by sessions that predate the IsInternal flag.
    private const string LegacyGuardStop =
        "[System: Explore budget exceeded — 30 consecutive read/explore calls with no write or plan. " +
        "This turn is being ended (explore_without_act). Stop and tell the user what you learned, " +
        "what you were looking for, and what you need from them. Do not attempt further tool calls.]";

    private static List<AcpEndpoints.HistoryMessageDto> Project(params Message[] msgs) =>
        AcpEndpoints.ProjectMessages(msgs);

    [Fact]
    public void FlaggedInternalMessage_IsSkipped_WhateverItsText()
    {
        var h = Project(
            new Message { Role = MessageRole.User, Content = "hi" },
            InternalNotices.Note("free-form steering text with no marker"),
            new Message { Role = MessageRole.Assistant, Content = "hello" });

        h.Select(x => x.Content).Should().Equal("hi", "hello");
    }

    [Fact]
    public void LegacyUnflaggedGuardNotes_AreSkipped()
    {
        var h = Project(
            new Message { Role = MessageRole.User, Content = "look around" },
            new Message { Role = MessageRole.User, Content = LegacyGuardStop },
            new Message { Role = MessageRole.Assistant, Content = "Here is what I found." });

        h.Select(x => x.Role).Should().Equal("user", "assistant");
        h.Should().NotContain(x => x.Content.Contains("[System:"));
    }

    [Fact]
    public void EveryGuardPrompt_IsHiddenOnReplay()
    {
        var texts = new List<string>
        {
            ExploreBudgetPrompts.Nudge(25),
            ExploreBudgetPrompts.Finish(50),
            ExploreBudgetPrompts.PostSuccessNudge(),
            ExploreBudgetPrompts.PostSuccessFinish(),
            DoomLoopPrompts.Nudge("Bash", DoomLoopTier.Nudge),
            DoomLoopPrompts.Nudge("Bash", DoomLoopTier.StrongNudge),
            DoomLoopPrompts.Nudge("Bash", DoomLoopTier.Escalate),
            DoomLoopPrompts.NudgeWithPattern("Bash", DoomLoopTier.Escalate, "ls", 3),
            ModeInstructions.StateNotice(false, [], false, null),
        };
        foreach (var t in texts)
            Project(new Message { Role = MessageRole.User, Content = t }).Should().BeEmpty(t[..Math.Min(40, t.Length)]);
    }

    [Theory]
    [InlineData("What does [System: x] mean?")]
    [InlineData("[System: pasted from a log]\nand then my question")]
    [InlineData("[System: no closing bracket")]
    [InlineData("[Note: not a system note]")]
    [InlineData("continue")]
    public void RealUserText_IsKept(string text)
    {
        InternalNotices.LooksLikeSystemNote(text).Should().BeFalse();
        Project(new Message { Role = MessageRole.User, Content = text }).Should().ContainSingle()
            .Which.Content.Should().Be(text);
    }

    [Fact]
    public void OnlyUserRoleMessages_AreTreatedAsInternal()
    {
        // An assistant reply that quotes a guard note stays visible.
        Project(new Message { Role = MessageRole.Assistant, Content = LegacyGuardStop }).Should().ContainSingle();
    }

    [Fact]
    public void ModeSwitchNotices_StillReachTheEditor()
    {
        // The editor draws these as a mode divider, so the projection must keep them.
        Project(new Message { Role = MessageRole.User, Content = ModeInstructions.SwitchedToBuild })
            .Should().ContainSingle();
    }

    [Fact]
    public void Flag_RoundTripsThroughSessionJson_AndIsOmittedWhenFalse()
    {
        var plain = JsonSerializer.Serialize(new Message { Role = MessageRole.User, Content = "hi" }, JsonOptions.Default);
        plain.Should().NotContain("is_internal");

        var json = JsonSerializer.Serialize(InternalNotices.Note("x"), JsonOptions.Default);
        json.Should().Contain("\"is_internal\":true");
        var back = JsonSerializer.Deserialize<Message>(json, JsonOptions.Default)!;
        back.IsInternal.Should().BeTrue();
        InternalNotices.IsInternal(back).Should().BeTrue();

        // A session file from before the flag existed still loads, unflagged.
        var old = JsonSerializer.Deserialize<Message>(
            "{\"role\":\"User\",\"content\":\"hi\",\"is_error\":false}", JsonOptions.Default)!;
        old.IsInternal.Should().BeFalse();
    }
}
