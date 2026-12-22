// SPDX-FileCopyrightText: 2024-2026 TruePath contributors <https://github.com/ForNeVeR/TruePath>
//
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Storage.FileSystem;
using Microsoft.Win32.SafeHandles;

namespace TruePath;

/// <summary>
/// Utility class for handling disk operations and obtaining real paths.
/// </summary>
internal static class DiskUtils
{
    // from https://github.com/dotnet/corefx/blob/9c06da6a34fcefa6fb37776ac57b80730e37387c/src/Common/src/System/IO/PathInternal.Windows.cs#L52
    /// <summary>
    /// The maximum path length for Windows.
    /// </summary>
    private const short WindowsMaxPath = short.MaxValue;

    private const string WindowsOnlyJustification = "Only called on Windows, which is checked by the callers.";

    /// <summary>
    /// Determines whether the specified path is a junction (mount point).
    /// </summary>
    /// <param name="path">The path to check.</param>
    /// <returns><see langword="true"/> if the specified path is a junction; otherwise, <see langword="false"/>.</returns>
        public static bool IsJunction(string path)
    {
        return TryGetReparseTag(path) == PInvoke.IO_REPARSE_TAG_MOUNT_POINT && !IsVolumeMountPoint(path);
    }

    /// <summary>
    /// Determines whether the specified path is a folder with a volume mounted on it.
    /// </summary>
    public static bool IsVolumeMountPoint(string path)
    {
        return TryGetReparseTag(path) == PInvoke.IO_REPARSE_TAG_MOUNT_POINT
            && TryGetMountPointTarget(path) is { } target
            && IsVolumeTarget(target);
    }

    /// <summary>
    /// Checks whether a mount point target is a volume, not a directory.
    /// </summary>
    internal static bool IsVolumeTarget(string substituteName) =>
        substituteName.StartsWith(@"\??\Volume{", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Tries to get the reparse tag for the specified path.
    /// </summary>
    /// <param name="path">The path to check.</param>
    /// <returns>
    /// The reparse tag if the path is a reparse point; otherwise, <see langword="null"/>.
    /// </returns>
    [SuppressMessage("Interoperability", "CA1416", Justification = WindowsOnlyJustification)]
    private static unsafe uint? TryGetReparseTag(string path)
    {
        using SafeFileHandle output = PInvoke.CreateFile(
            path,
            (uint)FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES,
            FILE_SHARE_MODE.FILE_SHARE_READ,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT);

        if (output.IsInvalid)
        {
            return null;
        }

        FILE_ATTRIBUTE_TAG_INFO info;
        bool success = PInvoke.GetFileInformationByHandleEx(
            output,
            FILE_INFO_BY_HANDLE_CLASS.FileAttributeTagInfo,
            new Span<byte>(&info, sizeof(FILE_ATTRIBUTE_TAG_INFO)));

        if (!success)
        {
            return null;
        }

        if ((info.FileAttributes & (uint)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_REPARSE_POINT) == 0)
        {
            return null;
        }

        return info.ReparseTag;
    }

    [SuppressMessage("Interoperability", "CA1416", Justification = WindowsOnlyJustification)]
    private static unsafe string? TryGetMountPointTarget(string path)
    {
        using SafeFileHandle handle = PInvoke.CreateFile(
            path,
            (uint)FILE_ACCESS_RIGHTS.FILE_READ_ATTRIBUTES,
            FILE_SHARE_MODE.FILE_SHARE_READ,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT);

        if (handle.IsInvalid)
        {
            return null;
        }

        var buffer = new byte[16 * 1024]; // largest possible answer
        uint size = 0;
        bool success;
        fixed (byte* output = buffer)
        {
            success = PInvoke.DeviceIoControl(
                new Windows.Win32.Foundation.HANDLE(handle.DangerousGetHandle()),
                PInvoke.FSCTL_GET_REPARSE_POINT,
                null, 0,
                output, (uint)buffer.Length,
                &size,
                null);
        }

        if (!success || size < 16)
        {
            return null;
        }

        // Bytes 8-11 say where the destination text is and how long it is.
        int start = 16 + BitConverter.ToUInt16(buffer, 8);
        int length = BitConverter.ToUInt16(buffer, 10);
        return start + length <= size
            ? System.Text.Encoding.Unicode.GetString(buffer, start, length)
            : null;
    }

    /// <summary>
    /// Gets the real (absolute) path of the specified <paramref name="path"/> depending on the operating system.
    /// </summary>
    /// <param name="path">The file path to resolve.</param>
    /// <returns>The resolved absolute path.</returns>
    internal static string GetRealPath(string path)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return GetWindowsRealPath(path);
        }

        return GetPosixRealPath(path);
    }

    /// <summary>
    /// Gets the real (absolute) path of the specified <paramref name="path"/> for POSIX systems.
    /// </summary>
    /// <param name="path">The file path to resolve.</param>
    /// <returns>The resolved absolute path, or the original path if resolution fails.</returns>
    private static string GetPosixRealPath(string path)
    {
        var ptr = Libc.RealPath(path, IntPtr.Zero);

        if (ptr == IntPtr.Zero)
        {
            return path;
        }

        try
        {
            return Marshal.PtrToStringAnsi(ptr)!; // never returns null since ptr is not zero here
        }
        finally
        {
            Libc.Free(ptr);
        }
    }

    /// <summary>
    /// Gets the real (absolute) path of the specified <paramref name="path"/> for Windows systems.
    /// </summary>
    /// <param name="path">The file path to resolve.</param>
    /// <returns>The resolved absolute path, or the original path if resolution fails.</returns>
    [SuppressMessage("Interoperability", "CA1416", Justification = WindowsOnlyJustification)]
    private static string GetWindowsRealPath(string path)
    {
        using var handle = PInvoke.CreateFile(path,
            (uint)FILE_ACCESS_RIGHTS.FILE_READ_EA,
            FILE_SHARE_MODE.FILE_SHARE_READ,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS);

        if (handle.IsInvalid)
        {
            return path;
        }

        return GetWindowsRealPathByHandle(handle) ?? path;
    }

    /// <summary>
    /// Gets the real (absolute) path by file handle for Windows systems.
    /// </summary>
    /// <param name="handle">The file handle.</param>
    /// <returns>The resolved absolute path, or <c>null</c> if resolution fails.</returns>
    [SuppressMessage("Interoperability", "CA1416", Justification = WindowsOnlyJustification)]
    private static string? GetWindowsRealPathByHandle(SafeFileHandle handle)
    {
        // this is called for each storage environment for the Data, Journals and Temp paths
        // WindowsMaxPath is 32K and although this is called only once we can have a lot of storage environments
        if (GetPath(256, out var realPath) == false)
        {
            if (GetPath((uint)WindowsMaxPath, out realPath) == false)
                return null;
        }

        if (string.IsNullOrWhiteSpace(realPath) || realPath is null)
        {
            return null;
        }

        //The string that is returned by this function uses the \?\ syntax
        if (realPath.Length >= 8 && realPath.AsSpan().StartsWith(@"\\?\UNC\".AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            // network path, replace `\\?\UNC\` with `\\`
            realPath = string.Concat("\\", realPath[7..]);
        }

        if (realPath.Length >= 4 && realPath.AsSpan().StartsWith(@"\\?\".AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            // local path, remove `\\?\`
            realPath = realPath.AsSpan(4).ToString();
        }

        return realPath;

        bool GetPath(uint bufferSize, out string? outputPath)
        {
            var charArray = ArrayPool<char>.Shared.Rent((int)bufferSize);

            var result = PInvoke.GetFinalPathNameByHandle(
                handle,
                charArray.AsSpan(0, (int)bufferSize),
                GETFINALPATHNAMEBYHANDLE_FLAGS.FILE_NAME_NORMALIZED);
            if (result == 0)
            {
                outputPath = null;
                ArrayPool<char>.Shared.Return(charArray);
                return false;
            }

            // return value is the size of the path
            if (result > bufferSize)
            {
                outputPath = null;
                ArrayPool<char>.Shared.Return(charArray);
                return false;
            }

            outputPath = new string(charArray, 0, (int)result);
            ArrayPool<char>.Shared.Return(charArray);
            return true;
        }
    }
}
