using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Microsoft.Win32;

namespace Fako.Interop;

/// <summary>
/// エクスプローラーおよび Rustyfiles のフォルダー右クリックメニューに
/// 「この場所をフェンスにする」を登録／解除する（HKCU + SendTo なので管理者権限不要）。
/// </summary>
internal static class ShellContextMenuRegistrar
{
    private const string VerbKeyName = "FakoMakeFence";
    private const string MenuLabel = "この場所をフェンスにする";

    private static readonly string[] ParentKeyPaths =
    {
        @"Software\Classes\Directory\shell",
        @"Software\Classes\Directory\Background\shell",
    };

    private static string SendToShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.SendTo),
        $"{MenuLabel}.lnk");

    public static bool IsRegistered()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"{ParentKeyPaths[0]}\{VerbKeyName}");
            return key is not null;
        }
        catch
        {
            return false;
        }
    }

    public static void SetRegistered(bool enable)
    {
        if (enable) Register();
        else Unregister();
    }

    public static void Register(string? exePath = null)
    {
        exePath ??= Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath)) return;

        // Directory\shell は "%1"、Directory\Background\shell は "%V" で対象フォルダーパスが渡される
        RegisterOne(ParentKeyPaths[0], exePath, "\"%1\"");
        RegisterOne(ParentKeyPaths[1], exePath, "\"%V\"");
        CreateSendToShortcut(exePath);
    }

    public static void RefreshPathIfRegistered()
    {
        if (!IsRegistered()) return;

        // 起動のたびにレジストリと .lnk を書き直さない。実行ファイルの場所が変わったか、
        // SendTo のショートカットが消えているときだけ登録し直す（書き込みは AV 等で遅くなり得る）。
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath)) return;
        if (MatchesRegisteredPath(exePath) && File.Exists(SendToShortcutPath)) return;

        Register(exePath);
    }

    private static bool MatchesRegisteredPath(string exePath) =>
        CommandEquals(ParentKeyPaths[0], $"\"{exePath}\" --add-portal \"%1\"")
        && CommandEquals(ParentKeyPaths[1], $"\"{exePath}\" --add-portal \"%V\"");

    private static bool CommandEquals(string parentPath, string expected)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"{parentPath}\{VerbKeyName}\command");
            return key?.GetValue(null) is string actual
                   && string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static void Unregister()
    {
        foreach (var parent in ParentKeyPaths)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(parent, writable: true);
                key?.DeleteSubKeyTree(VerbKeyName, throwOnMissingSubKey: false);
            }
            catch (Exception ex)
            {
                Log.Error($"コンテキストメニューの解除に失敗: {parent}", ex);
            }
        }
        try
        {
            var lnk = SendToShortcutPath;
            if (File.Exists(lnk)) File.Delete(lnk);
        }
        catch (Exception ex)
        {
            Log.Error("SendTo ショートカットの削除に失敗", ex);
        }
    }

    private static void RegisterOne(string parentPath, string exePath, string pathArg)
    {
        try
        {
            using var verbKey = Registry.CurrentUser.CreateSubKey($@"{parentPath}\{VerbKeyName}");
            verbKey.SetValue(null, MenuLabel);
            verbKey.SetValue("Icon", $"\"{exePath}\",0");

            using var cmdKey = verbKey.CreateSubKey("command");
            cmdKey.SetValue(null, $"\"{exePath}\" --add-portal {pathArg}");
        }
        catch (Exception ex)
        {
            Log.Error($"コンテキストメニューの登録に失敗: {parentPath}", ex);
        }
    }

    private static void CreateSendToShortcut(string exePath)
    {
        try
        {
            var lnkPath = SendToShortcutPath;
            var dir = Path.GetDirectoryName(lnkPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var link = (IShellLinkW)new ShellLinkCoClass();
            try
            {
                link.SetPath(exePath);
                link.SetArguments("--add-portal");
                link.SetDescription(MenuLabel);
                link.SetIconLocation(exePath, 0);
                ((IPersistFile)link).Save(lnkPath, false);
            }
            finally
            {
                Marshal.ReleaseComObject(link);
            }
        }
        catch (Exception ex)
        {
            Log.Error("SendTo ショートカットの作成に失敗", ex);
        }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLinkCoClass { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out ushort pwHotkey);
        void SetHotkey(ushort wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }
}
