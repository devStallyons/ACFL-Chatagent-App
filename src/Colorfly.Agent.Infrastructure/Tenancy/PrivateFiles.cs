using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Colorfly.Agent.Infrastructure.Tenancy;

/// <summary>
/// Finds files that somebody else could read or replace (E02 §6.3): the folder and the files in it must belong to the
/// user of this process and give no rights to the group or to others. Nothing is repaired: the cause must be found.
/// </summary>
internal static class PrivateFiles
{
    private const int CurrentFolder = -100; // AT_FDCWD
    private const int DoNotFollowLinks = 0x100; // AT_SYMLINK_NOFOLLOW: a link has mode 777 and is refused
    private const uint TypeModeAndOwner = 0x1 | 0x2 | 0x8; // STATX_TYPE | STATX_MODE | STATX_UID
    private const int FileNotFound = 2; // ENOENT

    /// <summary>One sentence per problem; empty when all is well or the folder does not exist.</summary>
    public static IReadOnlyList<string> FindProblems(string folder)
    {
        if (!OperatingSystem.IsLinux())
        {
            return [$"{folder}: file permissions can only be checked on Linux."];
        }

        if (!Directory.Exists(folder))
        {
            return [];
        }

        var user = geteuid();
        return Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
            .Prepend(folder)
            .Select(path => Check(path, user))
            .OfType<string>()
            .ToList();
    }

    private static string? Check(string path, uint user)
    {
        // struct statx has the same layout on every architecture: owner at byte 20, type and mode at byte 28.
        var status = new byte[256];
        var name = Encoding.UTF8.GetBytes(path + '\0');
        if (statx(CurrentFolder, name, DoNotFollowLinks, TypeModeAndOwner, status) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            return error == FileNotFound // SQLite removes its -wal and -shm files when nobody uses them
                ? null
                : $"{path}: cannot be checked ({new Win32Exception(error).Message}).";
        }

        var owner = BitConverter.ToUInt32(status, 20);
        var mode = BitConverter.ToUInt16(status, 28) & 0b111_111_111;
        if ((mode & 0b000_111_111) != 0)
        {
            return string.Create(
                CultureInfo.InvariantCulture, $"{path}: mode {Convert.ToString(mode, 8).PadLeft(4, '0')} gives rights to the group or to others.");
        }

        return owner == user ? null : string.Create(CultureInfo.InvariantCulture, $"{path}: belongs to user {owner}, not to user {user} of this process.");
    }

    [DllImport("libc")]
    private static extern uint geteuid();

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int folder, byte[] path, int flags, uint mask, [Out] byte[] status);
}
