using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Zphil.ReSharperCli.Tests.TestSupport;

/// <summary>Takes this process's access to a directory or a file away until the returned handle is disposed.</summary>
/// <remarks>
///     Off Windows a privileged process reaches a path whatever its mode, so a test that needs the denial skips
///     where it runs as one.
/// </remarks>
internal static class DeniedAccess
{
    /// <summary>
    ///     Makes <paramref name="directory" /> impossible for this process to list, leaving the files in it open to a
    ///     caller that names them.
    /// </summary>
    public static IDisposable ToListing(string directory)
    {
        return OperatingSystem.IsWindows() ? new DeniedListing(directory) : new ReducedMode(directory, UnixFileMode.UserExecute);
    }

    /// <summary>
    ///     Denies this process reading, rewriting, deleting and listing the file at <paramref name="filePath" />.
    /// </summary>
    /// <remarks>Off Windows the file's directory loses its whole mode, so nothing in it can be reached.</remarks>
    public static IDisposable ToReaching(string filePath)
    {
        string directory = Path.GetDirectoryName(filePath)!;
        return OperatingSystem.IsWindows() ? new DeniedReach(filePath, directory) : new ReducedMode(directory, UnixFileMode.None);
    }

    [SupportedOSPlatform("windows")]
    private sealed class DeniedListing : IDisposable
    {
        private readonly FileSystemAccessRule _deny;
        private readonly DirectoryInfo _directory;

        public DeniedListing(string directory)
        {
            _directory = new DirectoryInfo(directory);
            _deny = new FileSystemAccessRule(
                WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);

            DirectorySecurity security = _directory.GetAccessControl();
            security.AddAccessRule(_deny);
            _directory.SetAccessControl(security);
        }

        public void Dispose()
        {
            DirectorySecurity security = _directory.GetAccessControl();
            security.RemoveAccessRuleSpecific(_deny);
            _directory.SetAccessControl(security);
        }
    }

    /// <summary>Denies the current user a file, by one rule on it and one on its directory.</summary>
    /// <remarks>
    ///     A rule on the directory alone leaves the file open to a caller that names it. A rule on the file alone
    ///     leaves its attributes readable through the directory's listing, so <see cref="File.Exists" /> finds it.
    ///     The directory's rule covers deleting children too, because a user with that right on the directory can
    ///     delete a file whose own rule denies deletion (verified 2026-12-30, on NTFS).
    /// </remarks>
    [SupportedOSPlatform("windows")]
    private sealed class DeniedReach : IDisposable
    {
        private readonly DirectoryInfo _directory;
        private readonly FileSystemAccessRule _directoryDeny;
        private readonly FileInfo _file;
        private readonly FileSystemAccessRule _fileDeny;

        public DeniedReach(string filePath, string directory)
        {
            SecurityIdentifier user = WindowsIdentity.GetCurrent().User!;
            _file = new FileInfo(filePath);
            _directory = new DirectoryInfo(directory);
            _fileDeny = new FileSystemAccessRule(
                user,
                FileSystemRights.ReadData | FileSystemRights.WriteData | FileSystemRights.ReadAttributes | FileSystemRights.Delete,
                AccessControlType.Deny);
            _directoryDeny = new FileSystemAccessRule(
                user, FileSystemRights.ListDirectory | FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Deny);

            FileSecurity fileSecurity = _file.GetAccessControl();
            fileSecurity.AddAccessRule(_fileDeny);
            _file.SetAccessControl(fileSecurity);

            try
            {
                DirectorySecurity directorySecurity = _directory.GetAccessControl();
                directorySecurity.AddAccessRule(_directoryDeny);
                _directory.SetAccessControl(directorySecurity);
            }
            catch
            {
                RemoveFileDeny();
                throw;
            }
        }

        public void Dispose()
        {
            DirectorySecurity directorySecurity = _directory.GetAccessControl();
            directorySecurity.RemoveAccessRuleSpecific(_directoryDeny);
            _directory.SetAccessControl(directorySecurity);

            RemoveFileDeny();
        }

        private void RemoveFileDeny()
        {
            FileSecurity fileSecurity = _file.GetAccessControl();
            fileSecurity.RemoveAccessRuleSpecific(_fileDeny);
            _file.SetAccessControl(fileSecurity);
        }
    }

    [UnsupportedOSPlatform("windows")]
    private sealed class ReducedMode : IDisposable
    {
        private readonly string _directory;
        private readonly UnixFileMode _original;

        public ReducedMode(string directory, UnixFileMode mode)
        {
            _directory = directory;
            _original = File.GetUnixFileMode(directory);
            File.SetUnixFileMode(directory, mode);
        }

        public void Dispose()
        {
            File.SetUnixFileMode(_directory, _original);
        }
    }
}