using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace UltimateAiPlayer.Setup;

internal static class ShellShortcuts
{
    private static readonly Guid ShellLinkClass = new("00021401-0000-0000-C000-000000000046");

    public static void Update(string executable, string setup, bool remove)
    {
        // The Windows shell's COM interfaces can be used from the setup UI or a dedicated STA.
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolderOption.Create);
                var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs, Environment.SpecialFolderOption.Create);
                if (desktop.Length > 0)
                    UpdateLink(desktop, "Ultimate AI Player", executable, remove);
                if (programs.Length > 0)
                {
                    UpdateLink(programs, "Ultimate AI Player", executable, remove);
                    UpdateLink(programs, "Ultimate AI Player Setup", setup, remove);
                }
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            throw new IOException("Windows could not create or remove the application shortcut.", failure);
    }

    private static void UpdateLink(string directory, string name, string target, bool remove)
    {
        Directory.CreateDirectory(directory);
        var link = Path.GetFullPath(Path.Combine(directory, name + ".lnk"));
        if (remove && !File.Exists(link))
            return;

        var type = Type.GetTypeFromCLSID(ShellLinkClass, throwOnError: true)!;
        var value = Activator.CreateInstance(type)!;
        try
        {
            var shortcut = (IShellLinkW)value;
            var file = (IPersistFile)value;
            var existed = File.Exists(link);
            if (existed)
            {
                file.Load(link, 0);
                var existing = new StringBuilder(32768);
                shortcut.GetPath(existing, existing.Capacity, IntPtr.Zero, 4);
                if (!string.Equals(existing.ToString(), target, StringComparison.OrdinalIgnoreCase))
                    return;
            }

            if (remove)
            {
                File.Delete(link);
                return;
            }
            shortcut.SetPath(target);
            shortcut.SetWorkingDirectory(Path.GetDirectoryName(target)!);
            var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".lnk");
            try
            {
                file.Save(temporary, false);
                File.Move(temporary, link, overwrite: existed);
            }
            finally { File.Delete(temporary); }
        }
        finally { Marshal.FinalReleaseComObject(value); }
    }

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int size, IntPtr data, uint flags);
        void GetIDList(out IntPtr item);
        void SetIDList(IntPtr item);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder value, int size);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string value);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder folder, int size);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string folder);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int size);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int show);
        void SetShowCmd(int show);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder icon, int size, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string icon, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string relative, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string target);
    }
}
