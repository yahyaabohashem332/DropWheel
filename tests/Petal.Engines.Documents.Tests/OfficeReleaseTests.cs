using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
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

    // The encryption record of two presentations PowerPoint saved as .ppt, one with a password to open ("secret") and one with
    // only a password to modify: the provider's name, the salt and the encrypted verifier, nothing else of the files.
    private const string Provider = "0F00142FC6000000040002000C0000007E0000000C000000000000000168000004800000800000000100000000000000000000004D006900630072006F0073006F0066007400200045006E00680061006E006300650064002000430072007900700074006F0067007200610070006800690063002000500072006F00760069006400650072002000760031002E003000000010000000";
    private const string ToOpen = Provider + "5D37E9FC36B8E9A59319C382C12A998F2F97FA5DBF2142084B0C9C07003B64231400000094796BEEF4CD13E13C00F9DA618BF01FDD4AD916";
    private const string ToModify = Provider + "A291E66A4368C803C1FCCDB4899CDF541C1BDF33C284F595A65FF26D1F4DB25314000000B1DD7486DE2A5C59B4B27EE86DA7D541ECEF632C";

    [Theory]
    [InlineData("locked.ppt", true, ToOpen, true)]
    [InlineData("locked.pps", true, ToOpen, true)]
    // Encrypted with PowerPoint's fixed password: it opens without asking, read only.
    [InlineData("modify.ppt", true, ToModify, false)]
    [InlineData("plain.ppt", false, "", false)]
    // Said to be encrypted, but no verifier that can be read: left to PowerPoint, as before.
    [InlineData("odd.ppt", true, "0F00142F04000000DEADBEEF", false)]
    public void An_old_presentation_is_refused_only_when_it_needs_a_password_to_open(string name, bool encrypted, string record, bool refused)
    {
        var path = Path.Combine(Fixtures.Instance.NewOutputDir("office-ppt"), name);
        var user = new byte[64];
        // CurrentUserAtom: its header, size 20, then the token that says whether the file is encrypted.
        Convert.FromHexString("0000F60F18000000140000000000000000000000").CopyTo(user, 0);
        BitConverter.GetBytes(encrypted ? 0xF3D1C4DFu : 0xE391C05Fu).CopyTo(user, 12);
        byte[] document = [0, 0, 0xE8, 0x03, 0, 0, 0, 0, .. Convert.FromHexString(record), 0, 0, 0, 0];
        Storage.Write(path, ("Current User", user), ("PowerPoint Document", document));
        if (refused)
            Assert.Equal("This presentation is protected by a password.", Assert.Throws<NotSupportedException>(() => OfficeAutomation.RefuseEncrypted(path)).Message);
        else
            OfficeAutomation.RefuseEncrypted(path);
    }

    /// <summary>Compound files made by Windows' own structured storage.</summary>
    private static class Storage
    {
        public static void Write(string path, params (string Name, byte[] Bytes)[] streams)
        {
            // STGM_CREATE | STGM_READWRITE | STGM_SHARE_EXCLUSIVE
            Marshal.ThrowExceptionForHR(StgCreateDocfile(path, 0x1012, 0, out var storage));
            try
            {
                foreach (var (name, bytes) in streams)
                {
                    storage.CreateStream(name, 0x1012, 0, 0, out var stream);
                    stream.Write(bytes, bytes.Length, IntPtr.Zero);
                    stream.Commit(0);
                    Marshal.ReleaseComObject(stream);
                }
                storage.Commit(0);
            }
            finally
            {
                Marshal.ReleaseComObject(storage);
            }
        }

        [DllImport("ole32.dll", CharSet = CharSet.Unicode)]
        private static extern int StgCreateDocfile(string name, uint mode, uint reserved, out IStorage storage);

        [ComImport, Guid("0000000B-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IStorage
        {
            void CreateStream([MarshalAs(UnmanagedType.LPWStr)] string name, uint mode, uint reserved1, uint reserved2, out IStream stream);
            void OpenStream();
            void CreateStorage();
            void OpenStorage();
            void CopyTo();
            void MoveElementTo();
            void Commit(uint flags);
        }
    }
}
