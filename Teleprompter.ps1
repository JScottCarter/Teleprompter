# Starts the teleprompter: compiles Teleprompter.cs in memory (C# 5, .NET Framework) and runs it.
# Usage: powershell -STA -ExecutionPolicy Bypass -File Teleprompter.ps1 [script.txt]
param([string]$Script = '')
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
try {
    # Per-monitor DPI awareness before any window exists, so the strip lands on exact pixels on every screen.
    Add-Type -Namespace Native -Name Dpi -MemberDefinition '[DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);'
    [Native.Dpi]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null
    $names ='PresentationFramework', 'PresentationCore', 'WindowsBase', 'System.Xaml', 'System.Speech',
             'System.Web.Extensions', 'System.Windows.Forms', 'System.Drawing'
    foreach ($n in $names) { Add-Type -AssemblyName $n }
    $loaded = [AppDomain]::CurrentDomain.GetAssemblies()
    $refs = foreach ($n in $names) {
        ($loaded | Where-Object { $_.GetName().Name -eq $n } | Select-Object -First 1).Location
    }
    $refs = @($refs | Where-Object { $_ }) + 'System.Xml.dll', 'System.Core.dll'
    Add-Type -Path @((Join-Path $here 'Teleprompter.cs'), (Join-Path $here 'Look.cs'), (Join-Path $here 'Podcast.cs'), (Join-Path $here 'Review.cs'), (Join-Path $here 'Builder.cs')) -ReferencedAssemblies ($refs | Select-Object -Unique)
    if ($Script) { $Script = (Resolve-Path $Script).Path }
    [Prompter.App]::Run($here, $Script)
} catch {
    $msg = $_.Exception.ToString()
    $msg | Out-File -Encoding utf8 (Join-Path $here 'error.log') -Append
    Add-Type -AssemblyName PresentationFramework
    [System.Windows.MessageBox]::Show(($msg.Substring(0, [Math]::Min(1500, $msg.Length))), 'Teleprompter could not start') | Out-Null
    exit 1
}
