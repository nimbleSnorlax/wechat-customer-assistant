using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

internal static class KnowledgePicker
{
    internal const uint FolderButton = 100;
    private const int Cancelled = unchecked((int)0x800704C7);
    private const uint FileSystemPath = 0x80058000;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 3) return 1;
        try
        {
            var dialog = (IFileOpenDialog)Activator.CreateInstance(
                Type.GetTypeFromCLSID(new Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")));
            try
            {
                FileDialogOptions options;
                dialog.GetOptions(out options);
                dialog.SetOptions(options | FileDialogOptions.NoChangeDirectory | FileDialogOptions.ForceFileSystem |
                    FileDialogOptions.AllowMultiSelect | FileDialogOptions.FileMustExist | FileDialogOptions.DontAddToRecent);
                dialog.SetTitle(args[0]);
                dialog.SetOkButtonLabel("选择文件");
                dialog.SetFileTypes(1, new[] { new FileFilter { Name = args[1], Pattern = args[2] } });
                ((IFileDialogCustomize)dialog).AddPushButton(FolderButton, "选择文件夹");

                var events = new FolderChoice(dialog);
                uint cookie;
                dialog.Advise(events, out cookie);
                try
                {
                    int result = dialog.Show(WorkbenchWindow());
                    if (result == Cancelled) return 0;
                    Marshal.ThrowExceptionForHR(result);
                    if (events.Folder != null)
                    {
                        Console.WriteLine("folder");
                        WritePath(events.Folder);
                    }
                    else
                    {
                        Console.WriteLine("files");
                        WriteFileResults(dialog);
                    }
                    return 0;
                }
                finally
                {
                    dialog.Unadvise(cookie);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(dialog);
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetType().Name + " " + error.HResult.ToString("X8"));
            return 1;
        }
    }

    private static void WriteFileResults(IFileOpenDialog dialog)
    {
        IShellItemArray items;
        dialog.GetResults(out items);
        try
        {
            uint count;
            items.GetCount(out count);
            for (uint i = 0; i < count; i++)
            {
                IShellItem item;
                items.GetItemAt(i, out item);
                WritePath(ReadPath(item));
            }
        }
        finally
        {
            Marshal.ReleaseComObject(items);
        }
    }

    internal static string ReadPath(IShellItem item)
    {
        try
        {
            string path;
            item.GetDisplayName(FileSystemPath, out path);
            return path;
        }
        finally
        {
            Marshal.ReleaseComObject(item);
        }
    }

    private static void WritePath(string path)
    {
        Console.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(path)));
    }

    private static IntPtr WorkbenchWindow()
    {
        IntPtr window = GetForegroundWindow();
        var title = new StringBuilder(512);
        GetWindowText(window, title, title.Capacity);
        return title.ToString().Contains("微信客服助手") ? window : IntPtr.Zero;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maximum);
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class FolderChoice : IFileDialogEvents, IFileDialogControlEvents
{
    private readonly IFileOpenDialog dialog;
    internal string Folder { get; private set; }

    internal FolderChoice(IFileOpenDialog dialog)
    {
        this.dialog = dialog;
    }

    public int OnButtonClicked(IntPtr customize, uint control)
    {
        if (control != KnowledgePicker.FolderButton) return 0;
        string path = FolderPath(useSelection: true) ?? FolderPath(useSelection: false);
        if (path == null)
        {
            MessageBox.Show("请先打开或选中一个文件夹。", "选择文件夹", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }
        Folder = path;
        dialog.Close(0);
        return 0;
    }

    private string FolderPath(bool useSelection)
    {
        try
        {
            IShellItem item;
            if (useSelection) dialog.GetCurrentSelection(out item);
            else dialog.GetFolder(out item);
            string path = KnowledgePicker.ReadPath(item);
            return Directory.Exists(path) ? path : null;
        }
        catch (COMException)
        {
            return null;
        }
    }

    public int OnFileOk(IntPtr dialog) { return 0; }
    public int OnFolderChanging(IntPtr dialog, IntPtr folder) { return 0; }
    public int OnFolderChange(IntPtr dialog) { return 0; }
    public int OnSelectionChange(IntPtr dialog) { return 0; }
    public int OnShareViolation(IntPtr dialog, IntPtr item, out uint response) { response = 0; return 0; }
    public int OnTypeChange(IntPtr dialog) { return 0; }
    public int OnOverwrite(IntPtr dialog, IntPtr item, out uint response) { response = 0; return 0; }
    public int OnItemSelected(IntPtr customize, uint control, uint item) { return 0; }
    public int OnCheckButtonToggled(IntPtr customize, uint control, int isChecked) { return 0; }
    public int OnControlActivating(IntPtr customize, uint control) { return 0; }
}

[Flags]
internal enum FileDialogOptions : uint
{
    NoChangeDirectory = 0x00000008,
    ForceFileSystem = 0x00000040,
    AllowMultiSelect = 0x00000200,
    FileMustExist = 0x00001000,
    DontAddToRecent = 0x02000000,
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct FileFilter
{
    internal string Name;
    internal string Pattern;
}

[ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFileOpenDialog
{
    [PreserveSig] int Show(IntPtr parent);
    void SetFileTypes(uint count, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] FileFilter[] filters);
    void SetFileTypeIndex(uint index);
    void GetFileTypeIndex(out uint index);
    void Advise(IFileDialogEvents events, out uint cookie);
    void Unadvise(uint cookie);
    void SetOptions(FileDialogOptions options);
    void GetOptions(out FileDialogOptions options);
    void SetDefaultFolder(IShellItem item);
    void SetFolder(IShellItem item);
    void GetFolder(out IShellItem item);
    void GetCurrentSelection(out IShellItem item);
    void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
    void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
    void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
    void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
    void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
    void GetResult(out IShellItem item);
    void AddPlace(IShellItem item, uint alignment);
    void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
    void Close(int result);
    void SetClientGuid(ref Guid guid);
    void ClearClientData();
    void SetFilter(IntPtr filter);
    void GetResults(out IShellItemArray items);
    void GetSelectedItems(out IShellItemArray items);
}

[ComImport, Guid("E6FDD21A-163F-4975-9C8C-A69F1BA37034"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFileDialogCustomize
{
    void EnableOpenDropDown(uint id);
    void AddMenu(uint id, [MarshalAs(UnmanagedType.LPWStr)] string label);
    void AddPushButton(uint id, [MarshalAs(UnmanagedType.LPWStr)] string label);
}

[Guid("973510DB-7D7F-452B-8975-74A85828D354"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), ComVisible(true)]
public interface IFileDialogEvents
{
    [PreserveSig] int OnFileOk(IntPtr dialog);
    [PreserveSig] int OnFolderChanging(IntPtr dialog, IntPtr folder);
    [PreserveSig] int OnFolderChange(IntPtr dialog);
    [PreserveSig] int OnSelectionChange(IntPtr dialog);
    [PreserveSig] int OnShareViolation(IntPtr dialog, IntPtr item, out uint response);
    [PreserveSig] int OnTypeChange(IntPtr dialog);
    [PreserveSig] int OnOverwrite(IntPtr dialog, IntPtr item, out uint response);
}

[Guid("36116642-D713-4B97-9B83-7484A9D00433"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), ComVisible(true)]
public interface IFileDialogControlEvents
{
    [PreserveSig] int OnItemSelected(IntPtr customize, uint control, uint item);
    [PreserveSig] int OnButtonClicked(IntPtr customize, uint control);
    [PreserveSig] int OnCheckButtonToggled(IntPtr customize, uint control, int isChecked);
    [PreserveSig] int OnControlActivating(IntPtr customize, uint control);
}

[ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellItem
{
    void BindToHandler(IntPtr context, ref Guid handler, ref Guid iid, out IntPtr result);
    void GetParent(out IShellItem parent);
    void GetDisplayName(uint format, [MarshalAs(UnmanagedType.LPWStr)] out string path);
}

[ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellItemArray
{
    void BindToHandler(IntPtr context, ref Guid handler, ref Guid iid, out IntPtr result);
    void GetPropertyStore(int flags, ref Guid iid, out IntPtr store);
    void GetPropertyDescriptionList(IntPtr key, ref Guid iid, out IntPtr descriptions);
    void GetAttributes(uint flags, uint mask, out uint attributes);
    void GetCount(out uint count);
    void GetItemAt(uint index, out IShellItem item);
}
