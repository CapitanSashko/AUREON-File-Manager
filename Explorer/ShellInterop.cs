using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Explorer
{
    // Виклики Windows Shell: вікно «Властивості» та повне контекстне меню оболонки
    internal static class ShellInterop
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHELLEXECUTEINFO
        {
            public int cbSize;
            public uint fMask;
            public IntPtr hwnd;
            public string lpVerb;
            public string lpFile;
            public string lpParameters;
            public string lpDirectory;
            public int nShow;
            public IntPtr hInstApp;
            public IntPtr lpIDList;
            public string lpClass;
            public IntPtr hkeyClass;
            public uint dwHotKey;
            public IntPtr hIcon;
            public IntPtr hProcess;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO lpExecInfo);

        private const uint SEE_MASK_INVOKEIDLIST = 0x0000000C;
        private const int SW_SHOW = 5;

        // Стандартне вікно «Властивості» Windows
        public static void ShowProperties(string path, IntPtr owner)
        {
            var info = new SHELLEXECUTEINFO
            {
                cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
                fMask = SEE_MASK_INVOKEIDLIST,
                hwnd = owner,
                lpVerb = "properties",
                lpFile = path,
                nShow = SW_SHOW
            };

            if (!ShellExecuteEx(ref info))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    // Повне контекстне меню Провідника (з розширеннями: 7-Zip, Git тощо)
    internal static class ShellContextMenu
    {
        #region COM-інтерфейси та WinAPI

        private static readonly Guid IID_IShellFolder = new("000214E6-0000-0000-C000-000000000046");
        private static readonly Guid IID_IContextMenu = new("000214E4-0000-0000-C000-000000000046");

        [ComImport, Guid("000214E6-0000-0000-C000-000000000046"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellFolder
        {
            [PreserveSig]
            int ParseDisplayName(IntPtr hwnd, IntPtr pbc,
                [MarshalAs(UnmanagedType.LPWStr)] string pszDisplayName,
                ref uint pchEaten, out IntPtr ppidl, ref uint pdwAttributes);
            [PreserveSig] int EnumObjects(IntPtr hwnd, int grfFlags, out IntPtr ppenumIDList);
            [PreserveSig] int BindToObject(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int BindToStorage(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int CompareIDs(IntPtr lParam, IntPtr pidl1, IntPtr pidl2);
            [PreserveSig] int CreateViewObject(IntPtr hwndOwner, ref Guid riid, out IntPtr ppv);
            [PreserveSig]
            int GetAttributesOf(uint cidl,
                [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] apidl, ref uint rgfInOut);
            [PreserveSig]
            int GetUIObjectOf(IntPtr hwndOwner, uint cidl,
                [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IntPtr[] apidl,
                ref Guid riid, IntPtr rgfReserved, out IntPtr ppv);
        }

        [ComImport, Guid("000214E4-0000-0000-C000-000000000046"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IContextMenu
        {
            [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
            [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
            [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);
        }

        [ComImport, Guid("000214F4-0000-0000-C000-000000000046"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IContextMenu2
        {
            [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
            [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
            [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);
            [PreserveSig] int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);
        }

        [ComImport, Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IContextMenu3
        {
            [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
            [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
            [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);
            [PreserveSig] int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);
            [PreserveSig] int HandleMenuMsg2(uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr plResult);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int x; public int y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct CMINVOKECOMMANDINFOEX
        {
            public int cbSize;
            public int fMask;
            public IntPtr hwnd;
            public IntPtr lpVerb;
            public IntPtr lpParameters;
            public IntPtr lpDirectory;
            public int nShow;
            public int dwHotKey;
            public IntPtr hIcon;
            public IntPtr lpTitle;
            public IntPtr lpVerbW;
            public IntPtr lpParametersW;
            public IntPtr lpDirectoryW;
            public IntPtr lpTitleW;
            public POINT ptInvoke;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHParseDisplayName(string pszName, IntPtr pbc, out IntPtr ppidl,
            uint sfgaoIn, out uint psfgaoOut);

        [DllImport("shell32.dll")]
        private static extern int SHBindToParent(IntPtr pidl, ref Guid riid, out IntPtr ppv, out IntPtr ppidlLast);

        [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
        [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr hMenu);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern int TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

        private const int ID_FIRST = 1;
        private const int ID_LAST = 0x7FFF;
        private const uint CMF_EXTENDEDVERBS = 0x00000100;
        private const uint TPM_RIGHTBUTTON = 0x0002;
        private const uint TPM_RETURNCMD = 0x0100;
        private const int CMIC_MASK_UNICODE = 0x00004000;
        private const int CMIC_MASK_PTINVOKE = 0x20000000;
        private const int SW_SHOWNORMAL = 1;

        private const int WM_INITMENUPOPUP = 0x0117;
        private const int WM_DRAWITEM = 0x002B;
        private const int WM_MEASUREITEM = 0x002C;
        private const int WM_MENUCHAR = 0x0120;

        #endregion

        // Приховане вікно-власник меню: пересилає повідомлення підменю («Надіслати», «Відкрити за допомогою»)
        private sealed class MenuMessageWindow : NativeWindow
        {
            private readonly IContextMenu2 cm2;
            private readonly IContextMenu3 cm3;

            public MenuMessageWindow(IContextMenu2 cm2, IContextMenu3 cm3)
            {
                this.cm2 = cm2;
                this.cm3 = cm3;
                CreateHandle(new CreateParams());
            }

            protected override void WndProc(ref Message m)
            {
                switch (m.Msg)
                {
                    case WM_INITMENUPOPUP:
                    case WM_DRAWITEM:
                    case WM_MEASUREITEM:
                    case WM_MENUCHAR:
                        try
                        {
                            if (cm3 != null)
                            {
                                cm3.HandleMenuMsg2((uint)m.Msg, m.WParam, m.LParam, out IntPtr result);
                                m.Result = m.Msg == WM_MENUCHAR ? result
                                         : m.Msg == WM_INITMENUPOPUP ? IntPtr.Zero : (IntPtr)1;
                                return;
                            }
                            if (cm2 != null)
                            {
                                cm2.HandleMenuMsg((uint)m.Msg, m.WParam, m.LParam);
                                m.Result = m.Msg == WM_INITMENUPOPUP ? IntPtr.Zero : (IntPtr)1;
                                return;
                            }
                        }
                        catch { }
                        break;
                }
                base.WndProc(ref m);
            }
        }

        // Показує меню оболонки для списку шляхів (усі — з однієї папки)
        public static void Show(Control owner, IReadOnlyList<string> paths, Point screenPos, bool extended)
        {
            if (paths == null || paths.Count == 0) return;

            var pidls = new List<IntPtr>();        // повні PIDL (потрібно звільнити)
            var childPidls = new List<IntPtr>();   // відносні PIDL (вказують усередину повних)
            IShellFolder parent = null;
            IContextMenu cm = null;
            IntPtr hMenu = IntPtr.Zero;
            MenuMessageWindow wnd = null;

            try
            {
                foreach (var path in paths)
                {
                    if (SHParseDisplayName(path, IntPtr.Zero, out IntPtr pidl, 0, out _) != 0 || pidl == IntPtr.Zero)
                        continue;
                    pidls.Add(pidl);

                    Guid iidFolder = IID_IShellFolder;
                    if (SHBindToParent(pidl, ref iidFolder, out IntPtr folderPtr, out IntPtr child) != 0)
                        continue;

                    parent ??= (IShellFolder)Marshal.GetObjectForIUnknown(folderPtr);
                    Marshal.Release(folderPtr);
                    childPidls.Add(child);
                }

                if (parent == null || childPidls.Count == 0) return;

                Guid iidCm = IID_IContextMenu;
                int hr = parent.GetUIObjectOf(owner.Handle, (uint)childPidls.Count, childPidls.ToArray(),
                    ref iidCm, IntPtr.Zero, out IntPtr cmPtr);
                if (hr != 0 || cmPtr == IntPtr.Zero) return;

                cm = (IContextMenu)Marshal.GetObjectForIUnknown(cmPtr);
                Marshal.Release(cmPtr);

                hMenu = CreatePopupMenu();
                cm.QueryContextMenu(hMenu, 0, ID_FIRST, ID_LAST, extended ? CMF_EXTENDEDVERBS : 0);

                wnd = new MenuMessageWindow(cm as IContextMenu2, cm as IContextMenu3);

                SetForegroundWindow(wnd.Handle);
                int cmd = TrackPopupMenuEx(hMenu, TPM_RETURNCMD | TPM_RIGHTBUTTON,
                    screenPos.X, screenPos.Y, wnd.Handle, IntPtr.Zero);
                PostMessage(wnd.Handle, 0, IntPtr.Zero, IntPtr.Zero);   // WM_NULL — коректне закриття меню

                if (cmd >= ID_FIRST)
                {
                    var ici = new CMINVOKECOMMANDINFOEX
                    {
                        cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
                        fMask = CMIC_MASK_UNICODE | CMIC_MASK_PTINVOKE,
                        hwnd = owner.Handle,
                        lpVerb = (IntPtr)(cmd - ID_FIRST),
                        lpVerbW = (IntPtr)(cmd - ID_FIRST),
                        nShow = SW_SHOWNORMAL,
                        ptInvoke = new POINT { x = screenPos.X, y = screenPos.Y }
                    };
                    cm.InvokeCommand(ref ici);
                }
            }
            finally
            {
                if (hMenu != IntPtr.Zero) DestroyMenu(hMenu);
                wnd?.DestroyHandle();
                if (cm != null) Marshal.ReleaseComObject(cm);
                if (parent != null) Marshal.ReleaseComObject(parent);
                foreach (var p in pidls) Marshal.FreeCoTaskMem(p);
            }
        }
    }
}