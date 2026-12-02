using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FinderExplorerWinReveal
{
    internal static class Program
    {
        private const int SW_RESTORE = 9;
        private const int SW_SHOW = 5;

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr ILCreateFromPathW(string pszPath);

        [DllImport("shell32.dll")]
        private static extern void ILFree(IntPtr pidl);

        [DllImport("shell32.dll")]
        private static extern int SHOpenFolderAndSelectItems(
            IntPtr pidlFolder,
            uint cidl,
            IntPtr apidl,
            uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern void SwitchToThisWindow(IntPtr hWnd, bool fAltTab);

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int dwProcessId);

        [STAThread]
        private static int Main(string[] args)
        {
            if (args == null || args.Length < 2)
            {
                Console.Error.WriteLine("Usage: win-reveal <--reveal|--reveal-b64|--open|--open-b64> <path>");
                return 1;
            }

            string mode = args[0];
            string targetPath;
            try
            {
                if (mode == "--reveal-b64" || mode == "--open-b64")
                {
                    targetPath = Encoding.UTF8.GetString(Convert.FromBase64String(args[1]));
                    mode = (mode == "--reveal-b64") ? "--reveal" : "--open";
                }
                else
                {
                    targetPath = args[1];
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Invalid path argument: " + ex.Message);
                return 1;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(targetPath);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Invalid path: " + ex.Message);
                return 2;
            }

            bool exists = File.Exists(fullPath) || Directory.Exists(fullPath);
            if (!exists)
            {
                Console.Error.WriteLine("Path does not exist: " + fullPath);
                return 2;
            }

            try
            {
                AllowSetForegroundWindow(-1);
            }
            catch
            {
                // Ignore if restricted by OS policy.
            }

            if (mode == "--open")
            {
                ProcessStartInfo psi = new ProcessStartInfo(fullPath);
                psi.UseShellExecute = true;
                Process.Start(psi);
                if (Directory.Exists(fullPath))
                {
                    BringExplorerFolderToFront(fullPath);
                }
                return 0;
            }

            if (mode == "--reveal")
            {
                string root = Path.GetPathRoot(fullPath);
                if (!string.IsNullOrEmpty(root) &&
                    string.Equals(
                        fullPath.TrimEnd('\\'),
                        root.TrimEnd('\\'),
                        StringComparison.OrdinalIgnoreCase))
                {
                    ProcessStartInfo psi = new ProcessStartInfo("explorer.exe", "\"" + fullPath + "\"");
                    psi.UseShellExecute = true;
                    Process.Start(psi);
                    BringExplorerFolderToFront(fullPath);
                    return 0;
                }

                IntPtr pidl = ILCreateFromPathW(fullPath);
                if (pidl == IntPtr.Zero)
                {
                    Console.Error.WriteLine("ILCreateFromPathW failed for: " + fullPath);
                    return 3;
                }

                try
                {
                    int hr = SHOpenFolderAndSelectItems(pidl, 0, IntPtr.Zero, 0);
                    if (hr != 0)
                    {
                        Console.Error.WriteLine("SHOpenFolderAndSelectItems failed with HRESULT: 0x" + hr.ToString("X8"));
                        return 4;
                    }
                }
                finally
                {
                    ILFree(pidl);
                }

                string parentDir = Path.GetDirectoryName(fullPath.TrimEnd('\\'));
                if (!string.IsNullOrEmpty(parentDir))
                {
                    BringExplorerFolderToFront(parentDir);
                }
                return 0;
            }

            Console.Error.WriteLine("Unknown mode: " + mode);
            return 1;
        }

        private static string NormalizeFolderForCompare(string pathValue)
        {
            if (string.IsNullOrEmpty(pathValue)) return string.Empty;
            string trimmed = pathValue.Trim().Replace('/', '\\');
            if (trimmed.Length > 3)
            {
                trimmed = trimmed.TrimEnd('\\');
            }
            return trimmed;
        }

        private static void BringExplorerFolderToFront(string expectedFolder)
        {
            string normalizedTarget = NormalizeFolderForCompare(expectedFolder);
            if (string.IsNullOrEmpty(normalizedTarget)) return;

            Type shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null) return;

            object shellApp = null;
            try
            {
                shellApp = Activator.CreateInstance(shellType);
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    IntPtr foundHwnd = FindMatchingExplorerHwnd(shellApp, shellType, normalizedTarget);
                    if (foundHwnd != IntPtr.Zero)
                    {
                        ActivateWindow(foundHwnd);
                        return;
                    }
                    Thread.Sleep(45);
                }
            }
            catch
            {
                // Best-effort foreground activation; selection already completed.
            }
            finally
            {
                if (shellApp != null && Marshal.IsComObject(shellApp))
                {
                    try { Marshal.ReleaseComObject(shellApp); } catch { }
                }
            }
        }

        private static IntPtr FindMatchingExplorerHwnd(object shellApp, Type shellType, string normalizedTarget)
        {
            object windows = null;
            try
            {
                windows = shellType.InvokeMember("Windows", BindingFlags.InvokeMethod, null, shellApp, null);
                if (windows == null) return IntPtr.Zero;

                int count = Convert.ToInt32(windows.GetType().InvokeMember("Count", BindingFlags.GetProperty, null, windows, null));
                for (int i = count - 1; i >= 0; i--)
                {
                    object win = null;
                    try
                    {
                        win = windows.GetType().InvokeMember("Item", BindingFlags.InvokeMethod, null, windows, new object[] { i });
                        if (win == null) continue;

                        object urlObj = win.GetType().InvokeMember("LocationURL", BindingFlags.GetProperty, null, win, null);
                        string locationUrl = urlObj as string;
                        if (string.IsNullOrEmpty(locationUrl)) continue;

                        Uri uri;
                        if (!Uri.TryCreate(locationUrl, UriKind.Absolute, out uri) || !uri.IsFile) continue;

                        string winPath = NormalizeFolderForCompare(uri.LocalPath);
                        if (string.Equals(winPath, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                        {
                            object hwndObj = win.GetType().InvokeMember("HWND", BindingFlags.GetProperty, null, win, null);
                            long hwndVal = Convert.ToInt64(hwndObj);
                            if (hwndVal != 0)
                            {
                                return new IntPtr(hwndVal);
                            }
                        }
                    }
                    catch
                    {
                        // Ignore transient COM errors while explorer window initializes.
                    }
                    finally
                    {
                        if (win != null && Marshal.IsComObject(win))
                        {
                            try { Marshal.ReleaseComObject(win); } catch { }
                        }
                    }
                }
            }
            catch
            {
                // Ignore enumeration error.
            }
            finally
            {
                if (windows != null && Marshal.IsComObject(windows))
                {
                    try { Marshal.ReleaseComObject(windows); } catch { }
                }
            }
            return IntPtr.Zero;
        }

        private static void ActivateWindow(IntPtr hwnd)
        {
            if (IsIconic(hwnd))
            {
                ShowWindow(hwnd, SW_RESTORE);
            }
            else
            {
                ShowWindow(hwnd, SW_SHOW);
            }
            SwitchToThisWindow(hwnd, true);
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
    }
}
