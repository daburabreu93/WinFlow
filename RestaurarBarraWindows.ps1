Add-Type @"
using System;
using System.Runtime.InteropServices;
public class TaskbarRestore {
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindow(string lpClassName, string lpWindowName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string lpszClass, string lpszWindow);
    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
}
"@
$primary = [TaskbarRestore]::FindWindow("Shell_TrayWnd", $null)
if ($primary -ne [IntPtr]::Zero) { [TaskbarRestore]::ShowWindow($primary, 5) | Out-Null }
$sec = [IntPtr]::Zero
while ($true) {
    $sec = [TaskbarRestore]::FindWindowEx([IntPtr]::Zero, $sec, "Shell_SecondaryTrayWnd", $null)
    if ($sec -eq [IntPtr]::Zero) { break }
    [TaskbarRestore]::ShowWindow($sec, 5) | Out-Null
}
Write-Host "Barra de tareas de Windows restaurada." -ForegroundColor Green
