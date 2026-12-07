using System.Runtime.InteropServices;

namespace LaunchDeck.Interop;

/// <summary>
/// v3.0.0（需求② §3.2.3）：系统原生「打开」对话框的 COM 声明。
///
/// 为什么不是 Microsoft.Win32.OpenFileDialog：WPF 那个封装只暴露"选文件"，
/// 拿不到 <c>IFileDialogCustomize</c>，也就加不了「添加文件夹」自定义按钮 ——
/// 而原生对话框默认把"选中文件夹 + 点打开"解释成**进入该文件夹**，
/// 光靠它选不到"文件夹本身"（方案 §3.2.3 的技术约束）。
///
/// 三条纪律：
///   ① vtable 顺序必须与 shobjidl.h 完全一致，声明多少个方法就要按顺序摆对位置；
///      用不到的方法也照抄签名占位，宁多不少（少一个后面全部错位）。
///   ② 会失败的方法一律 [PreserveSig] 返回 HRESULT，人工判 HR 而不是让 CLR 抛。
///   ③ 所有 COM 对象用完 ReleaseComObject / Marshal.Release，泄漏会在长期驻留的托盘程序里累积。
/// </summary>
internal static class FileDialogNative
{
    public const uint FOS_FORCEFILESYSTEM = 0x00000040;
    public const uint FOS_PATHMUSTEXIST = 0x00000800;
    public const uint FOS_FILEMUSTEXIST = 0x00001000;
    public const uint FOS_NOCHANGEDIR = 0x00000008;
    public const uint FOS_DONTADDTORECENT = 0x02000000;

    /// <summary>GetDisplayName 的 SIGDN_FILESYSPATH：直接要本地路径</summary>
    public const int SIGDN_FILESYSPATH = unchecked((int)0x80058000);

    public const int S_OK = 0;
    public const int S_FALSE = 1;

    // ---------------- 基础接口 ----------------

    [ComImport]
    [Guid("42f85136-db7e-439c-85f1-e4075d135fc8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IFileDialog
    {
        // IModalWindow
        [PreserveSig] int Show(IntPtr parent);

        // IFileDialog —— 顺序严格照 shobjidl.h
        [PreserveSig] int SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
        [PreserveSig] int SetFileTypeIndex(uint iFileType);
        [PreserveSig] int GetFileTypeIndex(out uint piFileType);
        [PreserveSig] int Advise(IFileDialogEvents pfde, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOptions(uint fos);
        [PreserveSig] int GetOptions(out uint pfos);
        [PreserveSig] int SetDefaultFolder(IShellItem psi);
        [PreserveSig] int SetFolder(IShellItem psi);
        [PreserveSig] int GetFolder(out IShellItem ppsi);
        [PreserveSig] int GetCurrentSelection(out IShellItem ppsi);
        [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        [PreserveSig] int GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
        [PreserveSig] int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        [PreserveSig] int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
        [PreserveSig] int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        [PreserveSig] int GetResult(out IShellItem ppsi);
        [PreserveSig] int AddPlace(IShellItem psi, int fdap);
        [PreserveSig] int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        [PreserveSig] int Close(int hr);
        [PreserveSig] int SetClientGuid(ref Guid guid);
        [PreserveSig] int ClearClientData();
        [PreserveSig] int SetFilter(IntPtr pFilter);
    }

    [ComImport]
    [Guid("d57c7288-d4ad-4768-be02-9d969532d960")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IFileOpenDialog : IFileDialog
    {
        // 继承关系与 COM 一致（IFileOpenDialog : IFileDialog），.NET 会先铺基接口的槽位再追加下面两个，
        // 所以这里只声明**新增**的方法 —— 重复声明基接口方法会整体错位。
        [PreserveSig] int GetResults(out IShellItemArray ppenum);
        [PreserveSig] int GetSelectedItems(out IShellItemArray ppsai);
    }

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(int sigdnName, out IntPtr ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport]
    [Guid("b63ea76d-1f85-456f-a19c-48159efa858b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellItemArray
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppvOut);
        [PreserveSig] int GetPropertyStore(int flags, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetPropertyDescriptionList(IntPtr keyType, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetAttributes(int attribFlags, uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int GetCount(out uint pdwNumItems);
        [PreserveSig] int GetItemAt(uint dwIndex, out IShellItem ppsi);
        [PreserveSig] int EnumItems(out IntPtr ppenumShellItems);
    }

    /// <summary>
    /// 自定义控件。v3.0.1（BUG-0025）：**27 个方法按 shobjidl.h 顺序摆满**。
    ///
    /// v3.0.0 的版本块有三处错位，只是因为一直只用到前 3 个方法（EnableOpenDropDown /
    /// AddMenu / AddPushButton）才没炸：
    ///   ① 声明了一个**接口里不存在**的 <c>EnableControl</c>（那是 IFileDialogCustomize 的
    ///      早期文档笔误，实际方法叫 SetControlState）；
    ///   ② 少了 <c>GetControlState</c> / <c>SetControlState</c>；
    ///   ③ <c>SetControlLabel</c> 被排到第 20 槽（真实位置第 10），调用直接拿 E_NOINTERFACE。
    /// 后果：O-01 之前的「按钮文案动态切换」静默失效（c1 自检 label=0x80004002），
    /// 而且只要以后有人调用第 10 槽之后的方法，就会打到错误的虚函数上。
    /// 现在 O-01 已改成固定文案，不再依赖 SetControlLabel；这里仍按真实顺序修好，避免后续踩坑。
    /// </summary>
    [ComImport]
    [Guid("e6fdd21a-163f-4975-9c8c-a69f1ba37034")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IFileDialogCustomize
    {
        [PreserveSig] int EnableOpenDropDown(int dwIDCtl);                                   // 1
        [PreserveSig] int AddMenu(int dwIDCtl, [MarshalAs(UnmanagedType.LPWStr)] string pszLabel);   // 2
        [PreserveSig] int AddPushButton(int dwIDCtl, [MarshalAs(UnmanagedType.LPWStr)] string pszLabel); // 3
        [PreserveSig] int AddComboBox(int dwIDCtl);                                          // 4
        [PreserveSig] int AddRadioButtonList(int dwIDCtl);                                   // 5
        [PreserveSig] int AddCheckButton(int dwIDCtl, [MarshalAs(UnmanagedType.LPWStr)] string pszLabel, bool bChecked); // 6
        [PreserveSig] int AddEditBox(int dwIDCtl, [MarshalAs(UnmanagedType.LPWStr)] string pszText);  // 7
        [PreserveSig] int AddSeparator(int dwIDCtl);                                         // 8
        [PreserveSig] int AddText(int dwIDCtl, [MarshalAs(UnmanagedType.LPWStr)] string pszText);     // 9
        [PreserveSig] int SetControlLabel(int dwIDCtl, [MarshalAs(UnmanagedType.LPWStr)] string pszLabel); // 10
        [PreserveSig] int GetControlState(int dwIDCtl, out int pdwState);                     // 11
        [PreserveSig] int SetControlState(int dwIDCtl, int dwState);                          // 12
        [PreserveSig] int GetEditBoxText(int dwIDCtl, out IntPtr ppszText);                   // 13
        [PreserveSig] int SetEditBoxText(int dwIDCtl, [MarshalAs(UnmanagedType.LPWStr)] string pszText); // 14
        [PreserveSig] int GetCheckButtonState(int dwIDCtl, out bool pbChecked);               // 15
        [PreserveSig] int SetCheckButtonState(int dwIDCtl, bool bChecked);                     // 16
        [PreserveSig] int AddControlItem(int dwIDCtl, int dwIDItem, [MarshalAs(UnmanagedType.LPWStr)] string pszLabel); // 17
        [PreserveSig] int RemoveControlItem(int dwIDCtl, int dwIDItem);                        // 18
        [PreserveSig] int RemoveAllControlItems(int dwIDCtl);                                 // 19
        [PreserveSig] int GetControlItemState(int dwIDCtl, int dwIDItem, out int pdwState);     // 20
        [PreserveSig] int SetControlItemState(int dwIDCtl, int dwIDItem, int dwState);          // 21
        [PreserveSig] int GetSelectedControlItem(int dwIDCtl, out int pdwIDItem);              // 22
        [PreserveSig] int SetSelectedControlItem(int dwIDCtl, int dwIDItem);                    // 23
        [PreserveSig] int StartVisualGroup(int dwIDCtl, [MarshalAs(UnmanagedType.LPWStr)] string pszLabel); // 24
        [PreserveSig] int EndVisualGroup();                                                    // 25
        [PreserveSig] int MakeProminent(int dwIDCtl);                                           // 26
        [PreserveSig] int SetControlItemText(int dwIDCtl, int dwIDItem, [MarshalAs(UnmanagedType.LPWStr)] string pszLabel); // 27
    }

    /// <summary>对话框事件（取消操作返回 S_FALSE = 别关，这是"查重时不让用户确认"的关键）</summary>
    [ComImport]
    [Guid("973510DB-7D7F-452B-8975-74A85828D354")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IFileDialogEvents
    {
        [PreserveSig] int OnFileOk(IFileDialog pfd);
        [PreserveSig] int OnFolderChanging(IFileDialog pfd, IShellItem psiFolder);
        [PreserveSig] int OnFolderChange(IFileDialog pfd);
        [PreserveSig] int OnSelectionChange(IFileDialog pfd);
        [PreserveSig] int OnShareViolation(IFileDialog pfd, IShellItem psi, out int pResponse);
        [PreserveSig] int OnTypeChange(IFileDialog pfd);
        [PreserveSig] int OnOverwrite(IFileDialog pfd, IShellItem psi, out int pResponse);
    }

    /// <summary>
    /// 自定义控件事件。MSDN 明确：必须与 <see cref="IFileDialogEvents"/> 实现在**同一个对象**上，
    /// 对话框自己会 QI，不需要 IConnectionPoint。
    /// </summary>
    [ComImport]
    [Guid("36149969-0A8F-4c8b-8AF2-6D9B2C1E4C33")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IFileDialogControlEvents
    {
        [PreserveSig] int OnItemSelected(IFileDialogCustomize pfdc, int dwIDCtl, int dwIDItem);
        [PreserveSig] int OnButtonClicked(IFileDialogCustomize pfdc, int dwIDCtl);
        [PreserveSig] int OnCheckButtonToggled(IFileDialogCustomize pfdc, int dwIDCtl, bool bChecked);
        [PreserveSig] int OnControlActivating(IFileDialogCustomize pfdc, int dwIDCtl);
    }

    // ---------------- 辅助 ----------------

    /// <summary>FileOpenDialog 的类厂（CoCreateInstance 的托管写法）</summary>
    [ComImport]
    [Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
    public class FileOpenDialogRCW
    {
    }

    /// <summary>SetFileTypes 用的过滤器描述（名字 + 通配符）</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct COMDLG_FILTERSPEC
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string pszName;
        [MarshalAs(UnmanagedType.LPWStr)] public string pszSpec;
    }

    /// <summary>
    /// 取 Shell 项的本地路径。拿不到（此电脑 / 网络 / 库等虚拟节点）返回 null ——
    /// 调用方据此拒绝，而不是把 "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}" 这种字符串存进配置。
    /// </summary>
    public static string? TryGetPath(IShellItem? item)
    {
        if (item is null) return null;
        IntPtr ptr = IntPtr.Zero;
        try
        {
            if (item.GetDisplayName(SIGDN_FILESYSPATH, out ptr) != S_OK || ptr == IntPtr.Zero) return null;
            var path = Marshal.PtrToStringUni(ptr);
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (ptr != IntPtr.Zero) Marshal.FreeCoTaskMem(ptr);
        }
    }

    /// <summary>清空 selected items 数组并释放（GetSelectedItems 返回的是引用计数对象）</summary>
    public static void Release(object? com)
    {
        if (com is null) return;
        try
        {
            if (Marshal.IsComObject(com)) Marshal.ReleaseComObject(com);
        }
        catch
        {
            // 退出期释放失败不影响功能
        }
    }
}
