

using System.Diagnostics;
using System.Runtime.InteropServices;
using C64.IO;

namespace C64.Display
{

    internal static class NativeLoadFileDialog
    {
        /// <summary>Shows the native file picker and returns the selected loadable file path.</summary>
        public static string? Prompt() => Prompt(insertMedia: false);

        public static string? Prompt(bool insertMedia)
        {
            string title = insertMedia ? "Insert C64 disk, tape or PRG without resetting" : "Choose C64 file to load";
            string? path = null;

            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                path = PromptMac(title);
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                path = PromptWindows(title, insertMedia);
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                path = PromptLinux(title, insertMedia);

            if (string.IsNullOrWhiteSpace(path))
                return null;

            path = path.Trim();
            if (!File.Exists(path))
                return null;

            if (!LoadableFileTypes.IsLoadable(path))
            {
                Console.Error.WriteLine($"Unsupported file type: {Path.GetExtension(path)}");
                return null;
            }

            return path;
        }

        private static string? PromptMac(string title)
        {
            var psi = new ProcessStartInfo("osascript")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false
            };

            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add($"set c64File to choose file with prompt \"{title}\"");
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("POSIX path of c64File");

            return RunPickerProcess(psi);
        }

        private static string? PromptWindows(string title, bool insertMedia)
        {
            string filter = insertMedia ? "C64 media|*.d64;*.tap;*.t64;*.prg" : LoadableFileTypes.WindowsDialogFilter;
            string command =
                "Add-Type -AssemblyName System.Windows.Forms; " +
                "$dialog = New-Object System.Windows.Forms.OpenFileDialog; " +
                $"$dialog.Title = '{title}'; " +
                "$dialog.Filter = '" + filter + "'; " +
                "if ($dialog.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK) { [Console]::WriteLine($dialog.FileName) }";

            var psi = new ProcessStartInfo("powershell")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false
            };

            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-STA");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(command);

            return RunPickerProcess(psi);
        }

        private static string? PromptLinux(string title, bool insertMedia)
        {
            string patterns = insertMedia ? "*.d64 *.tap *.t64 *.prg" : LoadableFileTypes.LinuxPatternList;
            string? path = PromptZenity(title, patterns);
            return string.IsNullOrWhiteSpace(path) ? PromptKDialog(patterns) : path;
        }

        private static string? PromptZenity(string title, string patterns)
        {
            var psi = new ProcessStartInfo("zenity")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false
            };

            psi.ArgumentList.Add("--file-selection");
            psi.ArgumentList.Add("--title=" + title);
            psi.ArgumentList.Add("--file-filter=C64 files | " + patterns);
            psi.ArgumentList.Add("--file-filter=All files | *");

            return RunPickerProcess(psi);
        }

        private static string? PromptKDialog(string patterns)
        {
            var psi = new ProcessStartInfo("kdialog")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false
            };

            psi.ArgumentList.Add("--getopenfilename");
            psi.ArgumentList.Add(".");
            psi.ArgumentList.Add("C64 files (" + patterns + ")");

            return RunPickerProcess(psi);
        }

        private static string? RunPickerProcess(ProcessStartInfo psi)
        {
            try
            {
                using var process = Process.Start(psi);
                if (process is null)
                    return null;

                string output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();

                if (process.ExitCode != 0)
                    return null;

                return output
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault();
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return null;
            }
        }
    }
}
