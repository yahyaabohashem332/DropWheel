using Petal.Engines.Documents.Office;

namespace Petal.Engines.Documents.Tests;

/// <summary>What happens to an Office instance after a conversion, and files Office would stop to ask a password for.</summary>
public sealed class OfficeReleaseTests
{
    [Theory]
    [InlineData("Word", true, 0, "Quit")]
    [InlineData("Excel", true, 0, "Quit")]
    [InlineData("PowerPoint", true, 0, "Quit")]
    // The user double-clicked a file of their own while ours was open, and Office opened it in our instance.
    [InlineData("Word", true, 1, "HandOver")]
    [InlineData("Excel", true, 2, "HandOver")]
    [InlineData("PowerPoint", true, 1, "HandOver")]
    // Couldn't count: taken as someone's.
    [InlineData("Word", true, -1, "HandOver")]
    // PowerPoint the user already had open is theirs.
    [InlineData("PowerPoint", false, 0, "Leave")]
    [InlineData("PowerPoint", false, 3, "Leave")]
    public void An_instance_with_the_users_documents_is_never_quit(string app, bool owned, int open, string expected) =>
        Assert.Equal(expected, OfficeAutomation.ReleaseOf(Enum.Parse<OfficeApp>(app), owned, open).ToString());

    [Fact]
    public void A_presentation_with_a_password_is_refused_before_PowerPoint_starts()
    {
        var dir = Fixtures.Instance.NewOutputDir("office-encrypted");
        var locked = Path.Combine(dir, "locked.pptx");
        // An encrypted package is a compound file, not a zip.
        File.WriteAllBytes(locked, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0, 0, 0]);
        var error = Assert.Throws<NotSupportedException>(() => OfficeAutomation.RefuseEncrypted(locked));
        Assert.Equal("This presentation is protected by a password.", error.Message);
        var plain = Path.Combine(dir, "plain.pptx");
        File.WriteAllBytes(plain, [(byte)'P', (byte)'K', 3, 4, 0, 0, 0, 0, 0, 0]);
        OfficeAutomation.RefuseEncrypted(plain);
    }
}
