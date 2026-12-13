using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace WheelGuard;

internal static class StartupManager
{
    private const string LegacyRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string TaskName = "WheelGuard";

    private static string MarkerFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WheelGuard",
        "autostart.initialized");

    public static void RemoveLegacyRunEntry()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(LegacyRunKeyPath, writable: true);
            key?.DeleteValue(TaskName, throwOnMissingValue: false);
        }
        catch
        {
            // Ignore registry cleanup errors.
        }
    }

    public static void EnsureConfiguredOnFirstRun()
    {
        if (File.Exists(MarkerFilePath))
        {
            return;
        }

        RemoveLegacyRunEntry();
        (bool success, _) = SetEnabled(true);
        if (success)
        {
            string? dir = Path.GetDirectoryName(MarkerFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllText(MarkerFilePath, DateTime.UtcNow.ToString("O"));
        }
    }

    public static bool IsEnabled()
    {
        (int exitCode, _, _) = RunSchtasks($"/Query /TN \"{TaskName}\"");
        return exitCode == 0;
    }

    public static (bool Success, string? Error) SetEnabled(bool enable)
    {
        if (!enable)
        {
            (int deleteExit, string stdout, string stderr) = RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
            if (deleteExit == 0)
            {
                return (true, null);
            }

            string msg = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            // If the task didn't exist, consider disabling successful.
            if (msg.Contains("ERROR: The system cannot find", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("no encuentra el archivo", StringComparison.OrdinalIgnoreCase))
            {
                return (true, null);
            }

            return (false, msg.Trim());
        }

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath))
        {
            return (false, "No se pudo determinar la ruta del ejecutable.");
        }

        string exeDir = Path.GetDirectoryName(exePath) ?? string.Empty;
        string userId = WindowsIdentity.GetCurrent().Name;

        string escapedUser = SecurityElement.Escape(userId) ?? string.Empty;
        string escapedExePath = SecurityElement.Escape(exePath) ?? string.Empty;
        string escapedExeDir = SecurityElement.Escape(exeDir) ?? string.Empty;

        string xml = $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>Deshabilita la ruedita de volumen HID de los auriculares seleccionados al iniciar sesion sin mostrar UAC.</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{escapedUser}</UserId>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>{escapedUser}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>{escapedExePath}</Command>
      <WorkingDirectory>{escapedExeDir}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
""";

        string tempXml = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempXml, xml, Encoding.Unicode);
            (int exitCode, string stdout, string stderr) = RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{tempXml}\" /F");
            if (exitCode == 0)
            {
                return (true, null);
            }

            string err = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            return (false, err.Trim());
        }
        finally
        {
            try
            {
                File.Delete(tempXml);
            }
            catch
            {
                // Ignore temp file cleanup errors.
            }
        }
    }

    private static (int ExitCode, string StdOut, string StdErr) RunSchtasks(string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using Process? process = Process.Start(psi);
        if (process is null)
        {
            return (-1, string.Empty, "No se pudo iniciar schtasks.exe");
        }

        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout, stderr);
    }
}
