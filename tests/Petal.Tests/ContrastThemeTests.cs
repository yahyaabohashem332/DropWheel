using System.Windows;
using System.Windows.Media;
using Petal.App.Visuals;

namespace Petal.Tests;

/// <summary>With a Windows contrast theme on, DropWheel's windows take the colours chosen there.</summary>
public sealed class ContrastThemeTests
{
    [Fact]
    public void A_contrast_theme_gives_text_its_colour_and_a_chosen_item_the_highlight()
    {
        var r = new ResourceDictionary();
        ThemeResources.Contrast(r);
        Color Of(string key) => ((SolidColorBrush)r[key]).Color;
        Assert.Equal(SystemColors.WindowTextColor, Of("Petal.Text"));
        Assert.Equal(SystemColors.WindowColor, Of("Petal.Window"));
        Assert.Equal(SystemColors.HighlightColor, Of("Petal.Selection"));
        Assert.Equal(SystemColors.HighlightTextColor, Of("Petal.SelectionText"));
        // Nothing text lies on is the highlight colour, except a chosen item with its own text colour.
        foreach (var key in new[] { "Petal.Hover", "Petal.Control", "Petal.ControlHover", "Petal.Surface", "Petal.Field", "Petal.Popup" })
            Assert.NotEqual(SystemColors.HighlightColor, Of(key));
    }
}
