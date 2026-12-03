using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Lunokub;

internal static class ProfileShortcut
{
    public static void Save(string path, GameProfile profile, string executable)
    {
        if (!string.Equals(Path.GetExtension(path), ".lnk", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Укажите файл ярлыка с расширением .lnk.");
        if (!File.Exists(executable))
            throw new FileNotFoundException("Исполняемый файл Lunokub не найден.", executable);

        var type = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("Windows не предоставляет службу создания ярлыков.");
        dynamic shell = Activator.CreateInstance(type)!;
        dynamic? shortcut = null;
        try
        {
            shortcut = shell.CreateShortcut(path);
            shortcut.TargetPath = executable;
            shortcut.Arguments = $"--profile {profile.Id:N}";
            shortcut.WorkingDirectory = Path.GetDirectoryName(executable)!;
            shortcut.Description = profile.Name;
            shortcut.Save();
        }
        finally
        {
            if (shortcut is not null)
                Marshal.ReleaseComObject((object)shortcut);
            Marshal.ReleaseComObject((object)shell);
        }
    }
}
