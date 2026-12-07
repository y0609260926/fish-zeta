using System.Windows;
using FishZeta.Resources;
using FishZeta.Views;
using Xunit;

namespace FishZeta.Tests;

public sealed class FluentMessageBoxTests
{
    [Fact]
    public void ResolveIconSpec_None_IsHidden()
    {
        var spec = FluentMessageBox.ResolveIconSpec(MessageBoxImage.None);
        Assert.False(spec.Visible);
        Assert.Equal(string.Empty, spec.Glyph);
    }

    [Theory]
    [InlineData(MessageBoxImage.Information, "\uE946", "AccentSubtleFillBrush", "AccentTextBrush")]
    [InlineData(MessageBoxImage.Question, "\uE897", "AccentSubtleFillBrush", "AccentTextBrush")]
    [InlineData(MessageBoxImage.Warning, "\uE7BA", "StatusWarningBgBrush", "StatusWarningFgBrush")]
    [InlineData(MessageBoxImage.Error, "\uEA39", "StatusDangerBgBrush", "StatusDangerFgBrush")]
    public void ResolveIconSpec_MapsSemanticGlyphAndBrushes(
        MessageBoxImage image,
        string expectedGlyph,
        string expectedBgKey,
        string expectedFgKey)
    {
        var spec = FluentMessageBox.ResolveIconSpec(image);

        Assert.True(spec.Visible);
        Assert.Equal(expectedGlyph, spec.Glyph);
        Assert.Equal(expectedBgKey, spec.BackgroundResourceKey);
        Assert.Equal(expectedFgKey, spec.ForegroundResourceKey);
    }

    [Fact]
    public void ResolveButtonSpecs_Ok_SinglePrimaryDefaultButton()
    {
        var buttons = FluentMessageBox.ResolveButtonSpecs(MessageBoxButton.OK, MessageBoxImage.Information);

        var ok = Assert.Single(buttons);
        Assert.Equal(Strings.Common_Ok, ok.Text);
        Assert.Equal(MessageBoxResult.OK, ok.Result);
        Assert.Equal("FluentPrimaryButtonStyle", ok.StyleResourceKey);
        Assert.True(ok.IsDefault);
        Assert.True(ok.IsCancel);
    }

    [Fact]
    public void ResolveButtonSpecs_YesNo_Warning_UsesDangerConfirmButton()
    {
        var buttons = FluentMessageBox.ResolveButtonSpecs(MessageBoxButton.YesNo, MessageBoxImage.Warning);

        Assert.Equal(2, buttons.Count);
        Assert.Equal(Strings.Common_No, buttons[0].Text);
        Assert.Equal(MessageBoxResult.No, buttons[0].Result);
        Assert.Equal("FluentSecondaryButtonStyle", buttons[0].StyleResourceKey);
        Assert.True(buttons[0].IsCancel);

        Assert.Equal(Strings.Common_Yes, buttons[1].Text);
        Assert.Equal(MessageBoxResult.Yes, buttons[1].Result);
        Assert.Equal("FluentDangerButtonStyle", buttons[1].StyleResourceKey);
        Assert.True(buttons[1].IsDefault);
    }

    [Fact]
    public void ResolveButtonSpecs_YesNo_Question_UsesPrimaryConfirmButton()
    {
        var buttons = FluentMessageBox.ResolveButtonSpecs(MessageBoxButton.YesNo, MessageBoxImage.Question);

        Assert.Equal(2, buttons.Count);
        Assert.Equal("FluentPrimaryButtonStyle", buttons[1].StyleResourceKey);
    }

    [Fact]
    public void ResolveButtonSpecs_YesNoCancel_ReturnsCancelNoYesOrder()
    {
        var buttons = FluentMessageBox.ResolveButtonSpecs(MessageBoxButton.YesNoCancel, MessageBoxImage.Information);

        Assert.Equal(3, buttons.Count);
        Assert.Equal(MessageBoxResult.Cancel, buttons[0].Result);
        Assert.True(buttons[0].IsCancel);
        Assert.Equal(MessageBoxResult.No, buttons[1].Result);
        Assert.Equal(MessageBoxResult.Yes, buttons[2].Result);
        Assert.True(buttons[2].IsDefault);
    }

    [Theory]
    [InlineData(MessageBoxButton.OK, MessageBoxResult.OK)]
    [InlineData(MessageBoxButton.OKCancel, MessageBoxResult.Cancel)]
    [InlineData(MessageBoxButton.YesNo, MessageBoxResult.No)]
    [InlineData(MessageBoxButton.YesNoCancel, MessageBoxResult.Cancel)]
    public void ResolveDismissResult_ReturnsSafeNonConfirmingResult(MessageBoxButton button, MessageBoxResult expected)
    {
        Assert.Equal(expected, FluentMessageBox.ResolveDismissResult(button));
    }
}
