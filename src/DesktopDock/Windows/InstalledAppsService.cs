using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DesktopDock;

public sealed record InstalledApp(
    string Name,
    string Target,
    string SourceLabel,
    string Detail,
    bool IsPackaged);

internal static class InstalledAppsService
{
    [ModuleInitializer]
    internal static void RegisterDockTargets()
    {
        DockTargets.ShellAppExists = Exists;
        DockTargets.ShellAppDisplayName = GetDisplayName;
    }
    private const int ChangedMode = unchecked((int)0x80010106);
    private const uint SigdnNormalDisplay = 0;
    private const uint SigdnParentRelativeParsing = 0x80018001;

    private static readonly Guid FolderIdAppsFolder = new("1e87508d-89c2-42f0-8a7e-645a0f50ca58");
    private static readonly Guid BhidEnumItems = new("94f60519-2850-4924-aa5a-d15e84868039");

    private static readonly PropertyKey PkeyAppUserModelId = new(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5);
    private static readonly PropertyKey PkeyAppUserModelHostEnvironment = new(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 14);
    private static readonly PropertyKey PkeyAppUserModelPackageFamilyName = new(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 17);
    private static readonly PropertyKey PkeyLinkTargetParsingPath = new(new Guid("B9B4B3FC-2B51-4A42-B5D8-324146AFCF25"), 2);
    private static readonly PropertyKey PkeyLinkArguments = new(new Guid("436F2667-14E2-4FEB-B30A-146C53B5B674"), 100);

    internal static IReadOnlyList<InstalledApp> Discover(CancellationToken cancellationToken = default)
    {
        var results = new List<InstalledApp>();
        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        WithCom(() =>
        {
            IShellItem? folder = null;
            IEnumShellItems? enumerator = null;
            try
            {
                Guid shellItemId = typeof(IShellItem).GUID;
                if (SHGetKnownFolderItem(in FolderIdAppsFolder, 0, 0, in shellItemId, out folder) < 0 || folder is null)
                    return;

                Guid enumId = typeof(IEnumShellItems).GUID;
                if (folder.BindToHandler(0, in BhidEnumItems, in enumId, out nint enumPointer) < 0 || enumPointer == 0)
                    return;

                try
                {
                    enumerator = (IEnumShellItems)Marshal.GetObjectForIUnknown(enumPointer);
                }
                finally
                {
                    Marshal.Release(enumPointer);
                }

                while (enumerator.Next(1, out IShellItem? item, out uint fetched) == 0 && fetched == 1 && item is not null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        if (TryReadApp(item) is InstalledApp app && seenTargets.Add(app.Target))
                            results.Add(app);
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(item);
                    }
                }
            }
            finally
            {
                if (enumerator is not null)
                    Marshal.ReleaseComObject(enumerator);
                if (folder is not null)
                    Marshal.ReleaseComObject(folder);
            }
        });

        results.Sort((left, right) =>
        {
            int byName = StringComparer.CurrentCultureIgnoreCase.Compare(left.Name, right.Name);
            return byName != 0 ? byName : StringComparer.OrdinalIgnoreCase.Compare(left.Target, right.Target);
        });
        return results;
    }

    internal static bool Exists(string shellAppTarget)
    {
        if (!DockTargets.IsShellApp(shellAppTarget))
            return false;

        bool found = false;
        WithCom(() =>
        {
            Guid shellItemId = typeof(IShellItem).GUID;
            if (SHCreateItemFromParsingName(shellAppTarget, 0, in shellItemId, out IShellItem? item) >= 0 && item is not null)
            {
                found = true;
                Marshal.ReleaseComObject(item);
            }
        });
        return found;
    }

    internal static string? GetDisplayName(string shellAppTarget)
    {
        if (!DockTargets.IsShellApp(shellAppTarget))
            return null;

        string? displayName = null;
        WithCom(() =>
        {
            Guid shellItemId = typeof(IShellItem).GUID;
            if (SHCreateItemFromParsingName(shellAppTarget, 0, in shellItemId, out IShellItem? item) >= 0 && item is not null)
            {
                try
                {
                    if (item.GetDisplayName(SigdnNormalDisplay, out string? value) >= 0 && !string.IsNullOrWhiteSpace(value))
                        displayName = value.Trim();
                }
                finally
                {
                    Marshal.ReleaseComObject(item);
                }
            }
        });
        return displayName;
    }

    private static InstalledApp? TryReadApp(IShellItem item)
    {
        if (item is not IShellItem2 item2)
            return null;

        string? name = ReadDisplayName(item2, SigdnNormalDisplay);
        string? parsingName = ReadDisplayName(item2, SigdnParentRelativeParsing);
        string? appId = ReadString(item2, in PkeyAppUserModelId);
        if (string.IsNullOrWhiteSpace(appId))
            appId = parsingName;

        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(appId))
            return null;

        name = name.Trim();
        appId = appId.Trim();
        if (appId.Any(char.IsControl))
            return null;

        string? targetPath = ReadString(item2, in PkeyLinkTargetParsingPath);
        string? arguments = ReadString(item2, in PkeyLinkArguments);
        string? packageFamily = ReadString(item2, in PkeyAppUserModelPackageFamilyName);
        uint hostEnvironment = ReadUInt32(item2, in PkeyAppUserModelHostEnvironment);
        bool isPackaged = hostEnvironment != 0 || !string.IsNullOrWhiteSpace(packageFamily);

        if (isPackaged)
        {
            string target = DockTargets.AppsFolderPrefix + appId;
            return new InstalledApp(name, target, "商店 / 系统应用", FormatPackageDetail(packageFamily, appId), IsPackaged: true);
        }

        if (string.Equals(appId, "Microsoft.Windows.Explorer", StringComparison.OrdinalIgnoreCase))
        {
            string explorer = DockTargets.FileExplorerExecutable;
            return new InstalledApp(name, explorer, "系统应用", explorer, IsPackaged: true);
        }

        if (IsUninstallerName(name) || string.IsNullOrWhiteSpace(targetPath))
            return null;

        targetPath = targetPath.Trim();
        if (targetPath.StartsWith("::", StringComparison.Ordinal))
        {
            string target = DockTargets.AppsFolderPrefix + appId;
            return new InstalledApp(name, target, "系统应用", appId, IsPackaged: true);
        }

        if (!Path.IsPathFullyQualified(targetPath) ||
            !string.Equals(Path.GetExtension(targetPath), ".exe", StringComparison.OrdinalIgnoreCase))
            return null;

        string fileName = Path.GetFileName(targetPath);
        if (IsExcludedExecutable(fileName))
            return null;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(targetPath);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (!File.Exists(fullPath))
            return null;

        string launchTarget = string.IsNullOrWhiteSpace(arguments)
            ? fullPath
            : DockTargets.AppsFolderPrefix + appId;
        return new InstalledApp(name, launchTarget, "桌面应用", fullPath, IsPackaged: false);
    }

    private static bool IsUninstallerName(string name) =>
        name.Contains("uninstall", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("卸载", StringComparison.Ordinal);

    private static bool IsExcludedExecutable(string fileName) =>
        string.Equals(fileName, "hh.exe", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(fileName, "msiexec.exe", StringComparison.OrdinalIgnoreCase) ||
        fileName.Contains("unins", StringComparison.OrdinalIgnoreCase) ||
        fileName.Contains("uninstall", StringComparison.OrdinalIgnoreCase);

    private static string FormatPackageDetail(string? packageFamily, string appId)
    {
        string raw = string.IsNullOrWhiteSpace(packageFamily) ? appId : packageFamily;
        int separator = raw.IndexOf('_');
        return separator > 0 ? raw[..separator] : raw;
    }

    private static string? ReadDisplayName(IShellItem2 item, uint kind) =>
        item.GetDisplayName(kind, out string? value) >= 0 ? value : null;

    private static string? ReadString(IShellItem2 item, in PropertyKey key) =>
        item.GetString(in key, out string? value) >= 0 ? value : null;

    private static uint ReadUInt32(IShellItem2 item, in PropertyKey key) =>
        item.GetUInt32(in key, out uint value) >= 0 ? value : 0;

    private static void WithCom(Action action)
    {
        int initializeResult = CoInitializeEx(0, 0);
        if (initializeResult < 0 && initializeResult != ChangedMode)
            return;

        try
        {
            action();
        }
        catch (COMException)
        {
            // Shell enumeration or lookup failed for this environment.
        }
        finally
        {
            if (initializeResult >= 0)
                CoUninitialize();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PropertyKey(Guid formatId, uint propertyId)
    {
        private readonly Guid formatId = formatId;
        private readonly uint propertyId = propertyId;
    }

    [ComImport]
    [Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig]
        int BindToHandler(nint bindContext, in Guid handlerId, in Guid interfaceId, out nint result);

        [PreserveSig]
        int GetParent([MarshalAs(UnmanagedType.Interface)] out IShellItem? parent);

        [PreserveSig]
        int GetDisplayName(uint nameKind, [MarshalAs(UnmanagedType.LPWStr)] out string? name);

        [PreserveSig]
        int GetAttributes(uint mask, out uint attributes);

        [PreserveSig]
        int Compare([MarshalAs(UnmanagedType.Interface)] IShellItem other, uint hint, out int order);
    }

    [ComImport]
    [Guid("7E9FB0D3-919F-4307-AB2E-9B1860310C93")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem2
    {
        [PreserveSig]
        int BindToHandler(nint bindContext, in Guid handlerId, in Guid interfaceId, out nint result);

        [PreserveSig]
        int GetParent([MarshalAs(UnmanagedType.Interface)] out IShellItem? parent);

        [PreserveSig]
        int GetDisplayName(uint nameKind, [MarshalAs(UnmanagedType.LPWStr)] out string? name);

        [PreserveSig]
        int GetAttributes(uint mask, out uint attributes);

        [PreserveSig]
        int Compare([MarshalAs(UnmanagedType.Interface)] IShellItem other, uint hint, out int order);

        [PreserveSig]
        int GetPropertyStore(int flags, in Guid interfaceId, out nint store);

        [PreserveSig]
        int GetPropertyStoreWithCreateObject(int flags, nint createObject, in Guid interfaceId, out nint store);

        [PreserveSig]
        int GetPropertyStoreForKeys(nint keys, uint keyCount, int flags, in Guid interfaceId, out nint store);

        [PreserveSig]
        int GetPropertyDescriptionList(in PropertyKey keyType, in Guid interfaceId, out nint list);

        [PreserveSig]
        int Update(nint bindContext);

        [PreserveSig]
        int GetProperty(in PropertyKey key, out nint value);

        [PreserveSig]
        int GetCLSID(in PropertyKey key, out Guid value);

        [PreserveSig]
        int GetFileTime(in PropertyKey key, out long value);

        [PreserveSig]
        int GetInt32(in PropertyKey key, out int value);

        [PreserveSig]
        int GetString(in PropertyKey key, [MarshalAs(UnmanagedType.LPWStr)] out string? value);

        [PreserveSig]
        int GetUInt32(in PropertyKey key, out uint value);
    }

    [ComImport]
    [Guid("70629033-E363-4A28-A567-0DB78006E6D7")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumShellItems
    {
        [PreserveSig]
        int Next(uint count, [MarshalAs(UnmanagedType.Interface)] out IShellItem? item, out uint fetched);

        [PreserveSig]
        int Skip(uint count);

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int Clone([MarshalAs(UnmanagedType.Interface)] out IEnumShellItems? clone);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetKnownFolderItem(in Guid folderId, uint flags, nint token, in Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? item);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, nint bindContext, in Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? item);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint reserved, uint apartment);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();
}
