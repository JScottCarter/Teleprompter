# Webcam recorder helper for the teleprompter. Runs as a child process, reads one command per line on stdin,
# answers one line on stdout. Uses Windows' own MediaCapture (the Camera app's engine); nothing to install.
#   list                      -> "cams <name>|<name>..."
#   mics                      -> "mics <name>|<name>..."
#   init <camera>|<720|1080>|<mic or empty>  -> "ok init <camera> + <mic>" (keeps the camera open until release/quit)
#   start <full path.mp4>     -> "ok start <ms>"
#   stop                      -> "ok stop"
#   snap <full path.jpg>      -> "ok snap"
#   release                   -> "ok release"
#   quit
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null = [Windows.Media.Capture.MediaCapture, Windows.Media.Capture, ContentType = WindowsRuntime]
$null = [Windows.Media.MediaProperties.MediaEncodingProfile, Windows.Media.MediaProperties, ContentType = WindowsRuntime]
$null = [Windows.Media.MediaProperties.ImageEncodingProperties, Windows.Media.MediaProperties, ContentType = WindowsRuntime]
$null = [Windows.Storage.StorageFolder, Windows.Storage, ContentType = WindowsRuntime]
$null = [Windows.Devices.Enumeration.DeviceInformation, Windows.Devices.Enumeration, ContentType = WindowsRuntime]
$null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics.Imaging, ContentType = WindowsRuntime]
$null = [Windows.Media.FaceAnalysis.FaceDetector, Windows.Media.FaceAnalysis, ContentType = WindowsRuntime]
$null = [Windows.Storage.StorageFile, Windows.Storage, ContentType = WindowsRuntime]

$methods = [System.WindowsRuntimeSystemExtensions].GetMethods()
$asTaskOp = ($methods | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
    $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
$asTaskAct = ($methods | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
    $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncAction' })[0]
function Wait-Op($op, [Type]$t) { $task = $asTaskOp.MakeGenericMethod($t).Invoke($null, @($op)); $task.Wait(-1) | Out-Null; $task.Result }
function Wait-Act($op) { $task = $asTaskAct.Invoke($null, @($op)); $task.Wait(-1) | Out-Null }

function Get-Cams {
    Wait-Op ([Windows.Devices.Enumeration.DeviceInformation]::FindAllAsync(
        [Windows.Devices.Enumeration.DeviceClass]::VideoCapture)) ([Windows.Devices.Enumeration.DeviceInformationCollection])
}
function Get-Mics {
    Wait-Op ([Windows.Devices.Enumeration.DeviceInformation]::FindAllAsync(
        [Windows.Devices.Enumeration.DeviceClass]::AudioCapture)) ([Windows.Devices.Enumeration.DeviceInformationCollection])
}
function Get-StorageFile([string]$path) {
    $folder = Wait-Op ([Windows.Storage.StorageFolder]::GetFolderFromPathAsync((Split-Path $path))) ([Windows.Storage.StorageFolder])
    Wait-Op ($folder.CreateFileAsync((Split-Path $path -Leaf), [Windows.Storage.CreationCollisionOption]::GenerateUniqueName)) ([Windows.Storage.StorageFile])
}

$mc = $null; $quality = '1080'; $recording = $false
function Release-Cam { if ($script:mc) { try { if ($script:recording) { Wait-Act ($script:mc.StopRecordAsync()) } } catch {}; $script:mc.Dispose(); $script:mc = $null; $script:recording = $false } }

[Console]::Out.WriteLine('ready'); [Console]::Out.Flush()
while ($true) {
    $line = [Console]::In.ReadLine()
    if ($null -eq $line) { break }
    $line = $line -replace '^[^a-z]+', ''   # a byte-order mark (in any decoding) can lead the first line
    $cmd, $arg = $line.Trim() -split ' ', 2
    try {
        switch ($cmd) {
            'list' { $reply = 'cams ' + ((Get-Cams | ForEach-Object Name) -join '|') }
            'mics' { $reply = 'mics ' + ((Get-Mics | ForEach-Object Name) -join '|') }
            'init' {
                Release-Cam
                $name, $q, $micName = $arg -split '\|'
                if ($q) { $quality = $q }
                $cams = @(Get-Cams)
                if ($cams.Count -eq 0) { throw 'no camera found' }
                $cam = $cams | Where-Object { $_.Name -eq $name } | Select-Object -First 1
                if (-not $cam) { $cam = $cams[0] }
                $s = New-Object Windows.Media.Capture.MediaCaptureInitializationSettings
                $s.VideoDeviceId = $cam.Id
                $s.StreamingCaptureMode = [Windows.Media.Capture.StreamingCaptureMode]::AudioAndVideo
                $micLabel = 'Windows default mic'
                if ($micName) {
                    $mic = Get-Mics | Where-Object { $_.Name -eq $micName } | Select-Object -First 1
                    if ($mic) { $s.AudioDeviceId = $mic.Id; $micLabel = $mic.Name }
                }
                $mc = New-Object Windows.Media.Capture.MediaCapture
                Wait-Act ($mc.InitializeAsync($s))
                $reply = "ok init $($cam.Name) + $micLabel"
            }
            'start' {
                if (-not $mc) { throw 'camera not initialised' }
                $file = Get-StorageFile $arg
                $vq = if ($quality -eq '720') { [Windows.Media.MediaProperties.VideoEncodingQuality]::HD720p } else { [Windows.Media.MediaProperties.VideoEncodingQuality]::HD1080p }
                $prof = [Windows.Media.MediaProperties.MediaEncodingProfile]::CreateMp4($vq)
                $sw = [Diagnostics.Stopwatch]::StartNew()
                Wait-Act ($mc.StartRecordToStorageFileAsync($prof, $file))
                $recording = $true
                $reply = "ok start $($sw.ElapsedMilliseconds) $($file.Path)"
            }
            'stop' { if ($mc -and $recording) { Wait-Act ($mc.StopRecordAsync()) }; $recording = $false; $reply = 'ok stop' }
            'snap' {
                if (-not $mc) { throw 'camera not initialised' }
                $folder = Wait-Op ([Windows.Storage.StorageFolder]::GetFolderFromPathAsync((Split-Path $arg))) ([Windows.Storage.StorageFolder])
                $f = Wait-Op ($folder.CreateFileAsync((Split-Path $arg -Leaf), [Windows.Storage.CreationCollisionOption]::ReplaceExisting)) ([Windows.Storage.StorageFile])
                Wait-Act ($mc.CapturePhotoToStorageFileAsync([Windows.Media.MediaProperties.ImageEncodingProperties]::CreateJpeg(), $f))
                $reply = 'ok snap'
            }
            'face' {
                # Windows' built-in face detector on a still: "ok face x,y,w,h;x,y,w,h" (pixels), or "ok face" for none
                $sf = Wait-Op ([Windows.Storage.StorageFile]::GetFileFromPathAsync($arg)) ([Windows.Storage.StorageFile])
                $stream = Wait-Op ($sf.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
                $dec = Wait-Op ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
                $bgra = Wait-Op ($dec.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
                $bmp = [Windows.Graphics.Imaging.SoftwareBitmap]::Convert($bgra, [Windows.Graphics.Imaging.BitmapPixelFormat]::Gray8)
                $fd = Wait-Op ([Windows.Media.FaceAnalysis.FaceDetector]::CreateAsync()) ([Windows.Media.FaceAnalysis.FaceDetector])
                $faces = Wait-Op ($fd.DetectFacesAsync($bmp)) ([System.Collections.Generic.IList[Windows.Media.FaceAnalysis.DetectedFace]])
                $stream.Dispose()
                $reply = 'ok face ' + (($faces | ForEach-Object { $b = $_.FaceBox; "$($b.X),$($b.Y),$($b.Width),$($b.Height)" }) -join ';')
            }
            'camget' {
                if (-not $mc) { throw 'camera not initialised' }
                $vdc = $mc.VideoDeviceController; $e = 0.0; $ea = $false; $w = 0.0; $wa = $false
                $vdc.Exposure.TryGetValue([ref]$e) | Out-Null; $vdc.Exposure.TryGetAuto([ref]$ea) | Out-Null
                $vdc.WhiteBalance.TryGetValue([ref]$w) | Out-Null; $vdc.WhiteBalance.TryGetAuto([ref]$wa) | Out-Null
                $ec = $vdc.Exposure.Capabilities; $wc = $vdc.WhiteBalance.Capabilities
                $reply = "ok cam exp=$e expauto=$ea expmin=$($ec.Min) expmax=$($ec.Max) wb=$w wbauto=$wa wbmin=$($wc.Min) wbmax=$($wc.Max) wbstep=$($wc.Step)"
            }
            'camset' {
                # camset exp=<value|auto> wb=<kelvin|auto>   (either part optional)
                if (-not $mc) { throw 'camera not initialised' }
                $vdc = $mc.VideoDeviceController; $done = @()
                foreach ($kv in ($arg -split ' ')) {
                    $k, $v = $kv -split '=', 2
                    $ctl = if ($k -eq 'exp') { $vdc.Exposure } elseif ($k -eq 'wb') { $vdc.WhiteBalance } else { $null }
                    if (-not $ctl) { continue }
                    if ($v -eq 'auto') { $ok = $ctl.TrySetAuto($true) }
                    else { $ctl.TrySetAuto($false) | Out-Null; $ok = $ctl.TrySetValue([double]::Parse($v, [Globalization.CultureInfo]::InvariantCulture)) }
                    $done += "$k=$v($ok)"
                }
                $reply = 'ok camset ' + ($done -join ' ')
            }
            'release' { Release-Cam; $reply = 'ok release' }
            'quit' { Release-Cam; [Console]::Out.WriteLine('ok quit'); [Console]::Out.Flush(); exit 0 }
            default { $reply = "err unknown command $cmd" }
        }
    } catch {
        $msg = $_.Exception.Message
        if ($_.Exception.InnerException) { $msg = $_.Exception.InnerException.Message }
        $reply = 'err ' + ($msg -replace '\s+', ' ')
    }
    [Console]::Out.WriteLine($reply); [Console]::Out.Flush()
}
Release-Cam
