using System;
using System.IO;
using System.Runtime.InteropServices;

namespace DesktopBox.Native;

public static class Shell32
{
    public const uint SHGFI_ICON = 0x000000100;
    public const uint SHGFI_LARGEICON = 0x000000000;
    public const uint SHGFI_PIDL = 0x000000008;

    // 文件路径形式
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHGetFileInfo")]
    public static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes,
        ref SHFILEINFO psfi, uint cbSizeFileInfo, uint uFlags);

    // PIDL 形式(用于系统图标等 Shell 虚拟项)
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHGetFileInfo")]
    public static extern IntPtr SHGetFileInfoByPidl(IntPtr pidl, uint dwFileAttributes,
        ref SHFILEINFO psfi, uint cbSizeFileInfo, uint uFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "ExtractIconExW")]
    public static extern uint ExtractIconEx(string lpszFile, int nIconIndex,
        out IntPtr phiconLarge, out IntPtr phiconSmall, uint nIcons);

    /// <summary>把解析名(如 ::{CLSID})解析为 PIDL。成功返回 0。</summary>
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern int SHParseDisplayName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszName, IntPtr pbc,
        out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll")]
    public static extern void ILFree(IntPtr pidl);

    // 系统图像列表(比 SHGFI_ICON 对虚拟文件夹更可靠:"网络"等 CLSID 在 SHGFI_ICON 下常返回空图标)
    public const uint SHGFI_SYSICONINDEX = 0x000004000;
    public const uint SHIL_LARGE = 0x000000000;
    public const uint ILD_NORMAL = 0x000000000;

    [DllImport("shell32.dll", EntryPoint = "SHGetImageList")]
    public static extern int SHGetImageList(uint iImageList, [In] ref Guid riid, out IntPtr ppv);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    // ===== SHChangeNotifyRegister:接收 shell 变化通知(图标更新/关联变化/回收站变更等)=====
    // 用于系统图标自动刷新:回收站清空后图标从"满"变"空"、"此电脑"盘符变化等都会发通知。

    public const uint SHCNE_RENAMEITEM = 0x00000001;
    public const uint SHCNE_CREATE = 0x00000002;        // 文件创建(删文件进回收站触发)
    public const uint SHCNE_DELETE = 0x00000004;        // 文件删除(回收站清空触发)
    public const uint SHCNE_UPDATEITEM = 0x00000800;    // 项目更新
    public const uint SHCNE_UPDATEDIR = 0x00001000;     // 目录更新(回收站内容变化)
    public const uint SHCNE_UPDATEIMAGE = 0x00008000;   // 系统图标列表更新
    public const uint SHCNE_ASSOCCHANGED = 0x08000000;  // 文件关联变化(图标可能变)
    public const uint SHCNE_RENAMEFOLDER = 0x00020000;
    public const uint SHCNE_RMDIR = 0x00000010;

    public const uint SHCNRF_InterruptLevel = 0x0001;
    public const uint SHCNRF_ShellLevel = 0x0002;
    public const uint SHCNRF_NewDelivery = 0x8000;       // 接收指针形式的 PIDL 列表(必须配合此标志)

    /// <summary>注册一个窗口接收 shell 变化通知。成功返回注册 ID(>0),失败返回 0。</summary>
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern uint SHChangeNotifyRegister(
        IntPtr hwnd,            // 接收通知消息的窗口
        uint fSources,          // SHCNRF_*
        uint fEvents,           // 关注的事件 SHCNE_*
        uint wMsg,              // shell 把通知作为此消息号发送给 hwnd
        int cEntries,
        [In] ref SHChangeNotifyEntry pfsne);

    /// <summary>取消注册。</summary>
    [DllImport("shell32.dll")]
    public static extern bool SHChangeNotifyDeregister(uint ulID);

    // ===== SHChangeNotify(主动广播,不是 Register)=====
    // 出盒/落盘后通知 Explorer 桌面目录刷新,否则图标位置/新文件可能要等下次 F5 才出现。

    public const uint SHCNF_PATHW = 0x0005;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern void SHChangeNotify(uint wEventId, uint uFlags, string? pszItem1, string? pszItem2);

    /// <summary>通知条目。pidl 为 IntPtr.Zero 表示"全局/所有"。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SHChangeNotifyEntry
    {
        public IntPtr pidl;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fRecursive;
    }

    // ===== 移到回收站 / 复制 / 移动 / 重命名(SHFileOperation):explorer 这些操作就是它 =====

    public const uint FO_MOVE = 1;
    public const uint FO_COPY = 2;
    public const uint FO_DELETE = 3;
    public const uint FO_RENAME = 4;

    /// <summary>进回收站(可还原)。没有它就是永久删除 —— 绝不能漏。</summary>
    public const ushort FOF_ALLOWUNDO = 0x0040;
    public const ushort FOF_NOCONFIRMATION = 0x0010;
    public const ushort FOF_SILENT = 0x0004;
    public const ushort FOF_NOERRORUI = 0x0400;
    /// <summary>目标已存在时自动改名(Windows 自己生成"xxx - 副本")。桌面复制粘贴要的就是它。</summary>
    public const ushort FOF_RENAMEONCOLLISION = 0x0008;
    public const ushort FOF_NOCONFIRMMKDIR = 0x0200;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int SHFileOperationW(ref SHFILEOPSTRUCT lpFileOp);

    /// <summary>仅测试用:true 时 <see cref="FileOperation"/> 走托管实现,不碰壳的 UI 组件。
    ///
    /// 原因:壳操作会创建进度/冲突对话框,而 CI runner(Windows 服务会话、无交互桌面)里
    /// 这些 UI 组件建不起来,直接让测试宿主进程崩掉
    /// (实测:Process terminated. Encountered infinite recursion while looking up
    ///  resource 'Arg_NullReferenceException')。生产环境恒为 false,始终走真正的壳。
    /// </summary>
    public static bool UseManagedFallbackForTests { get; set; }

    /// <summary>用<b>壳的文件操作</b>完成复制/移动/重命名 —— 这正是资源管理器自己用的那条路,
    /// 所以进度条、同名冲突对话框(替换/跳过/保留两者)、错误提示、撤销栈都与 explorer 一致。
    ///
    /// <paramref name="destination"/>:复制/移动时是目标<b>文件夹</b>;重命名时是目标<b>完整路径</b>。
    /// <paramref name="renameOnCollision"/>:true = 同名时由 Windows 自动改名(生成"xxx - 副本"),
    /// 桌面复制粘贴要的就是这个;false = 让壳弹标准冲突框。
    /// 返回 Win32 错误码(0 = 成功,1223 = 用户取消)。</summary>
    public static int FileOperation(IEnumerable<string> sources, string destination, uint function,
        bool renameOnCollision = false, IntPtr owner = default)
    {
        var list = sources
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (list.Count == 0 || string.IsNullOrWhiteSpace(destination)) return 0;

        if (UseManagedFallbackForTests) return ManagedFallback(list, destination, function, renameOnCollision);

        int flags = FOF_NOCONFIRMATION | FOF_NOCONFIRMMKDIR;
        if (renameOnCollision) flags |= FOF_RENAMEONCOLLISION;
        // 刻意不加 FOF_SILENT / FOF_NOERRORUI:要有进度条、冲突框、错误框,才是 explorer 的行为

        var operation = new SHFILEOPSTRUCT
        {
            hwnd = owner,
            wFunc = function,
            pFrom = string.Join('\0', list) + "\0\0",
            pTo = destination + "\0\0",
            fFlags = (ushort)flags
        };

        var rc = SHFileOperationW(ref operation);
        if (rc == 0 && operation.fAnyOperationsAborted) return 1223;   // ERROR_CANCELLED
        return rc;
    }

    /// <summary>测试/无壳环境下的等价实现(不做 UI、不参与撤销栈、不含本地化的副本命名)。</summary>
    private static int ManagedFallback(List<string> list, string destination, uint function, bool renameOnCollision)
    {
        try
        {
            foreach (var source in list)
            {
                switch (function)
                {
                    case FO_RENAME:
                        if (Directory.Exists(source)) Directory.Move(source, destination);
                        else File.Move(source, destination);
                        break;

                    case FO_MOVE:
                    {
                        var dest = Path.Combine(destination, Path.GetFileName(source));
                        if (Directory.Exists(source)) Directory.Move(source, dest);
                        else File.Move(source, dest);
                        break;
                    }

                    default:   // FO_COPY
                    {
                        var dest = Path.Combine(destination, Path.GetFileName(source));
                        if (renameOnCollision && (File.Exists(dest) || Directory.Exists(dest)))
                        {
                            var name = Path.GetFileNameWithoutExtension(source);
                            var ext = Path.GetExtension(source);
                            dest = Path.Combine(destination, $"{name} - Copy{ext}");
                            for (var i = 2; i < 1000 && (File.Exists(dest) || Directory.Exists(dest)); i++)
                                dest = Path.Combine(destination, $"{name} - Copy ({i}){ext}");
                        }
                        if (Directory.Exists(source)) CopyTree(source, dest);
                        else File.Copy(source, dest, overwrite: false);
                        break;
                    }
                }
            }
            return 0;
        }
        catch (Exception ex)
        {
            var code = ex.HResult & 0xFFFF;
            return code == 0 ? 5 : code;
        }
    }

    private static void CopyTree(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(dest, Path.GetRelativePath(source, file));
            var parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.Copy(file, target, overwrite: false);
        }
    }

    /// <summary>把一批路径移到回收站(等同 explorer 里按 Delete)。
    /// 返回 Win32 错误码:<b>0 = 成功</b>,非 0 = 失败原因(见 <see cref="DescribeDeleteFailure"/>)。
    /// 以前返回 bool,失败原因被丢掉、界面只写日志 —— 用户按 Delete 看不到任何反应。</summary>
    public static int MoveToRecycleBin(IEnumerable<string> paths, IntPtr owner)
    {
        var list = paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (list.Count == 0) return 0;

        // pFrom 要是"双 null 结尾"的路径串
        var operation = new SHFILEOPSTRUCT
        {
            hwnd = owner,
            wFunc = FO_DELETE,
            pFrom = string.Join('\0', list) + "\0\0",
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI
        };

        var rc = SHFileOperationW(ref operation);
        if (rc == 0 && operation.fAnyOperationsAborted) return 1223;   // ERROR_CANCELLED
        return rc;
    }

    /// <summary>把 <see cref="MoveToRecycleBin"/> 的返回码映射到提示文案的资源键。
    /// 抽成纯函数是为了能单测每种失败原因都被认出来。</summary>
    public static string DescribeDeleteFailure(int rc) => rc switch
    {
        2 or 3 => "dialog.delete.notFound",          // ERROR_FILE_NOT_FOUND / ERROR_PATH_NOT_FOUND
        5 => "dialog.delete.accessDenied",           // ERROR_ACCESS_DENIED
        32 or 33 => "dialog.delete.inUse",           // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION
        1223 => "dialog.delete.cancelled",           // ERROR_CANCELLED
        _ => "dialog.delete.failed"
    };

    /// <summary>解析通知携带的 PIDL 列表(NewDelivery 模式:WPARAM=数量,LPARAM=PIDL 数组指针)。
    /// 原生签名 (HANDLE,DWORD,PIDLIST**,LONG*)，必须用 IntPtr/int，勿用 uint（x64 截断即 AV）。当前无调用，仅备查。</summary>
    [DllImport("shell32.dll")]
    public static extern IntPtr SHChangeNotification_Lock(IntPtr hChange, uint dwProcId,
        out IntPtr ppidl, out int pcevent);
    [DllImport("shell32.dll")]
    public static extern bool SHChangeNotification_Unlock(IntPtr hLock);
}

/// <summary>系统图像列表 COM 接口(IImageList)。只声明到 GetIcon。
/// 注意 vtable 顺序：GetIcon 前还有 Remove/Copy 两个槽，已补齐占位，勿删。
/// 必须在 STA 线程调用(见 IconExtractorService.ExtractSystemIcon)。</summary>
[ComImport, Guid("46EB5926-582E-4017-9FDF-E899822AA095"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IImageList
{
    void Add(IntPtr hbmImage, IntPtr hbmMask, out int pi);
    void ReplaceIcon(int i, IntPtr hicon, out int pi);
    void SetOverlayImage(int iImage, int iOverlay);
    void Replace(int i, IntPtr hbmImage, IntPtr hbmMask);
    void AddMasked(IntPtr hbmImage, uint crMask, out int pi);
    void Draw(IntPtr pimldp);
    void Remove(int i);
    void Copy(int i, IntPtr punkSrc, int iSrc, uint uFlags);
    // PreserveSig:直接拿 HRESULT,失败(如 iIcon 越界)不抛 COM 异常,便于记录真实 hr
    [PreserveSig]
    int GetIcon(int i, uint flags, out IntPtr picon);
}
