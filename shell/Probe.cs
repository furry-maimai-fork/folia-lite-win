using System;
using System.IO;
using System.Reflection;
using Microsoft.Win32;

internal static class Probe
{
    private static void Main()
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        var link = Path.Combine(desktop, "Folia-Probe-CSharp.lnk");
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            Console.WriteLine("progid=" + (type != null));
            var shell = Activator.CreateInstance(type);
            var shortcut = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { link });
            shortcut.GetType().InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { @"C:\Windows\System32\notepad.exe" });
            shortcut.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
            Console.WriteLine("lnk=" + File.Exists(link));
        }
        catch (Exception error)
        {
            Console.WriteLine("lnk-error: " + error);
        }
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\FoliaProbeCSharp"))
            {
                key.SetValue("DisplayName", "probe");
            }
            Console.WriteLine("reg=true");
        }
        catch (Exception error)
        {
            Console.WriteLine("reg-error: " + error.Message);
        }
        try { File.Delete(link); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\FoliaProbeCSharp", false); } catch { }
    }
}
