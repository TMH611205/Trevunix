using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Trevunix.Services;

/// <summary>
///     The icon Windows shows for a file (exe, shortcut, ...) and Store app logos, cached by path.
///     The first ask returns null, so the view falls back to a symbol, and reads the icon in the
///     background: reading dozens of them from disk on the UI thread froze the window.
///     <c>loaded</c> then runs on the calling (UI) thread, unless there is no icon to show.
/// </summary>
public static class IconService
{
    private const uint ShgfiIcon = 0x100;
    private const uint ShgfiLargeIcon = 0x0;

    private static readonly ConcurrentDictionary<string, Task<ImageSource?>> Cache = new(
        StringComparer.OrdinalIgnoreCase
    );

    // One at a time: asked by several threads at once, the shell returns no icon for some files.
    private static readonly TaskScheduler OneAtATime =
        new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;

    public static ImageSource? ForFile(string? path, Action loaded) =>
        Get("file:", path, LoadShellIcon, loaded);

    public static ImageSource? ForImage(string? path, Action loaded) =>
        Get("image:", path, LoadImage, loaded);

    private static ImageSource? Get(
        string kind,
        string? path,
        Func<string, ImageSource?> load,
        Action loaded
    )
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        var image = Cache.GetOrAdd(
            kind + path,
            _ =>
                Task.Factory.StartNew(
                    () => File.Exists(path) ? load(path) : null,
                    CancellationToken.None,
                    TaskCreationOptions.None,
                    OneAtATime
                )
        );
        if (image.IsCompletedSuccessfully)
            return image.Result;
        _ = TellAsync(image, loaded);
        return null;
    }

    private static async Task TellAsync(Task<ImageSource?> image, Action loaded)
    {
        if (await image is not null)
            loaded();
    }

    private static ImageSource? LoadShellIcon(string path)
    {
        var info = new ShFileInfo();
        var result = SHGetFileInfo(
            path,
            0,
            ref info,
            (uint)Marshal.SizeOf<ShFileInfo>(),
            ShgfiIcon | ShgfiLargeIcon
        );
        if (result == IntPtr.Zero || info.hIcon == IntPtr.Zero)
            return null;

        try
        {
            var image = Imaging.CreateBitmapSourceFromHIcon(
                info.hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions()
            );
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException)
        {
            return null;
        }
        finally
        {
            DestroyIcon(info.hIcon);
        }
    }

    private static ImageSource? LoadImage(string path)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(path);
            image.DecodePixelWidth = 64;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or NotSupportedException
                        or UnauthorizedAccessException
                        or FileFormatException
            )
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHGetFileInfoW")]
    private static extern IntPtr SHGetFileInfo(
        string path,
        uint attributes,
        ref ShFileInfo info,
        uint size,
        uint flags
    );

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);
}
