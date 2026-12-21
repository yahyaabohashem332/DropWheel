using Petal.App.Screen;

namespace Petal.Tests;

public class WorkspaceNameTests
{
    [Theory]
    [InlineData("petal-site — Visual Studio Code", "Visual Studio Code", "petal-site")]
    [InlineData("لوحة المشروع - Google Chrome", "Google Chrome", "لوحة المشروع")]
    [InlineData("الصفحة الرئيسية – Figma", "Figma", "الصفحة الرئيسية")]
    [InlineData("Visual Studio Code", "Visual Studio Code", "Visual Studio Code")]
    [InlineData("Notes about Figma", "Figma", "Notes about Figma")]
    public void A_title_doesnt_repeat_the_programs_name(string title, string app, string shown) =>
        Assert.Equal(shown, SaveWorkspaceWindow.WithoutApp(title, app));
}
