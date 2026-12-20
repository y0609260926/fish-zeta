using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.Services;
using Xunit;

namespace FishZeta.Tests;

public sealed class AutoRuleEngineTests
{
    [Fact]
    public void MatchRule_MatchesExtensionsFoldersAndFallbackByPriority()
    {
        var rules = ConfigService.CreateDefaultRules();

        var appRule = AutoRuleEngine.MatchRule(@"C:\Users\Test\Desktop\VSCode.lnk", isDirectory: false, rules);
        var docRule = AutoRuleEngine.MatchRule(@"C:\Users\Test\Desktop\Spec.PDF", isDirectory: false, rules);
        var dirRule = AutoRuleEngine.MatchRule(@"C:\Users\Test\Desktop\Projects", isDirectory: true, rules);
        var fallbackRule = AutoRuleEngine.MatchRule(@"C:\Users\Test\Desktop\random.xyz", isDirectory: false, rules);
        var ignored = AutoRuleEngine.MatchRule(@"C:\Users\Test\Desktop\desktop.ini", isDirectory: false, rules);

        Assert.Equal(Strings.DefaultFence_Apps, appRule?.TargetFenceTitle);
        Assert.Equal(Strings.DefaultFence_Docs, docRule?.TargetFenceTitle);
        Assert.Equal(Strings.DefaultFence_Folders, dirRule?.TargetFenceTitle);
        Assert.Equal(Strings.DefaultFence_Others, fallbackRule?.TargetFenceTitle);
        Assert.Null(ignored);
    }

    [Fact]
    public void OrganizeEntries_CreatesMissingFencesAndAvoidsDuplicates()
    {
        var config = ConfigService.CreateDefaultConfig();
        var entries = new List<DesktopEntry>
        {
            new(@"C:\Desktop\App.lnk", false),
            new(@"C:\Desktop\Photo.png", false),
            new(@"C:\Desktop\WorkDir", true),
            new(@"C:\Desktop\desktop.ini", false)
        };

        var first = AutoRuleEngine.OrganizeEntries(entries, config, 1920, 1040);

        Assert.Equal(3, first.AddedItems.Count);
        Assert.Equal(2, first.CreatedFences.Count); // 媒体素材 + 文件夹 (常用应用 already existed)
        Assert.Contains(config.Fences, f => f.Title == Strings.DefaultFence_Media && f.Items.Count == 1);
        Assert.Contains(config.Fences, f => f.Title == Strings.DefaultFence_Folders && f.Items.Count == 1);

        // Re-running with same entries should not duplicate
        var second = AutoRuleEngine.OrganizeEntries(entries, config, 1920, 1040);
        Assert.Empty(second.AddedItems);
        Assert.Empty(second.CreatedFences);
    }

    [Fact]
    public void ExtensionMatches_HandlesDelimitersCaseWildcardsAndLeadingDots()
    {
        Assert.True(AutoRuleEngine.ExtensionMatches(".PDF", ".doc; .pdf, .txt"));
        Assert.True(AutoRuleEngine.ExtensionMatches("pdf", "pdf .txt"));
        Assert.True(AutoRuleEngine.ExtensionMatches(".png", ".jpg\tpng"));
        Assert.True(AutoRuleEngine.ExtensionMatches(".bin", "*"));
        Assert.True(AutoRuleEngine.ExtensionMatches(".bin", ".*"));
        Assert.False(AutoRuleEngine.ExtensionMatches(".md", ".pdf;.; .txt"));
        Assert.False(AutoRuleEngine.ExtensionMatches("", ".pdf"));
        Assert.False(AutoRuleEngine.ExtensionMatches(".", ".pdf"));
    }
}
