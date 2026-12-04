# Webcam recorder helper for the teleprompter. Runs as a child process, reads one command per line on stdin,
# answers one line on stdout. Uses Windows' own MediaCapture (the Camera app's engine); nothing to install.
#   list                      -> "cams <name>|<name>..."
#   mics                      -> "mics <name>|<name>..."
#   init <camera>|<720|1080>|<mic or empty>|<raw or empty>|<second camera or empty>
#                             -> "ok init <camera> + <mic> raw=<yes|no> cam2=<name|no>" (keeps the camera open until release/quit)
#                             With a second camera, every .mp4 take also records it to cam2\<same name> beside the take
#                             (same mic in both files, so the edit can line them up by their sound).
#   snap2 <full path.jpg>     -> "ok snap2" (a still from the second camera)
#   ainit <mic or empty>|<raw|default>|<second mic or empty>  -> "ok ainit <mic> level=<0-100> raw=<yes|no> air=<yes|no>"
#                             (audio only, no camera is opened). With a second mic, every .wav take also records it to
#                             air\<same name> beside the take: the top end for a blend (voice_blend.py).
#   micvol [0-100]            -> "ok micvol <level>" (Windows' level for the open mic; no number = just read it)
#   start <full path.mp4|.wav> -> "ok start <ms> <path>" (.wav = lossless audio only)
#   stop                      -> "ok stop"
#   snap <full path.jpg>      -> "ok snap"
#   release                   -> "ok release"
#   quit
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object Text.UTF8Encoding $false   # names like Intel(R) arrive intact
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null = [Windows.Media.Capture.MediaCapture, Windows.Media.Capture, ContentType = WindowsRuntime]
$null = [Windows.Media.AudioProcessing, Windows.Media, ContentType = WindowsRuntime]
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
function Find-Mic([string]$name) {
    # a special character (the R in Intel's name) can arrive garbled, so those match anything
    Get-Mics | Where-Object { $name -eq $_.Name -or $name -match ('^' + ([regex]::Escape($_.Name) -replace '[^\x00-\x7F]', '.{1,3}') + '$') } | Select-Object -First 1
}
function Open-Mic($dev, [bool]$raw) {
    $s = New-Object Windows.Media.Capture.MediaCaptureInitializationSettings
    $s.StreamingCaptureMode = [Windows.Media.Capture.StreamingCaptureMode]::Audio
    if ($dev) { $s.AudioDeviceId = $dev.Id }
    if ($raw) { $s.AudioProcessing = [Windows.Media.AudioProcessing]::Raw }
    $m = New-Object Windows.Media.Capture.MediaCapture
    try { Wait-Act ($m.InitializeAsync($s)) } catch { $m.Dispose(); throw }
    $m
}
function Wav-Profile {
    $p = [Windows.Media.MediaProperties.MediaEncodingProfile]::CreateWav([Windows.Media.MediaProperties.AudioEncodingQuality]::High)
    $p.Audio = [Windows.Media.MediaProperties.AudioEncodingProperties]::CreatePcm(48000, 1, 16)
    $p
}
function Get-StorageFile([string]$path) {
    $folder = Wait-Op ([Windows.Storage.StorageFolder]::GetFolderFromPathAsync((Split-Path $path))) ([Windows.Storage.StorageFolder])
    Wait-Op ($folder.CreateFileAsync((Split-Path $path -Leaf), [Windows.Storage.CreationCollisionOption]::GenerateUniqueName)) ([Windows.Storage.StorageFile])
}

$mc = $null; $quality = '1080'; $recording = $false
$mc2 = $null; $rec2 = $false      # the second mic of a blended podcast take
$mcB = $null; $recB = $false      # the second camera of a video take
$volBefore = $null      # the mic's Windows level before a podcast take changed it; put back on release
function Release-Cam {
    if ($script:mcB) { try { if ($script:recB) { Wait-Act ($script:mcB.StopRecordAsync()) } } catch {}; $script:mcB.Dispose(); $script:mcB = $null; $script:recB = $false }
    if ($script:mc2) { try { if ($script:rec2) { Wait-Act ($script:mc2.StopRecordAsync()) } } catch {}; $script:mc2.Dispose(); $script:mc2 = $null; $script:rec2 = $false }
    if ($script:mc) { if ($null -ne $script:volBefore) { try { $script:mc.AudioDeviceController.VolumePercent = $script:volBefore } catch {}; $script:volBefore = $null }; try { if ($script:recording) { Wait-Act ($script:mc.StopRecordAsync()) } } catch {}; $script:mc.Dispose(); $script:mc = $null; $script:recording = $false } }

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
                $name, $q, $micName, $proc, $name2 = $arg -split '\|'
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
                    $mic = Find-Mic $micName
                    if ($mic) { $s.AudioDeviceId = $mic.Id; $micLabel = $mic.Name }
                }
                # 'raw' (from the sound check) asks Windows to skip its own noise suppression and level pumping, as in podcast mode
                $isRaw = 'no'
                foreach ($try in $(if ($proc -eq 'raw') { 'raw', 'default' } else { , 'default' })) {
                    $s.AudioProcessing = if ($try -eq 'raw') { [Windows.Media.AudioProcessing]::Raw } else { [Windows.Media.AudioProcessing]::Default }
                    $mc = New-Object Windows.Media.Capture.MediaCapture
                    try { Wait-Act ($mc.InitializeAsync($s)); if ($try -eq 'raw') { $isRaw = 'yes' }; break }
                    catch { $mc.Dispose(); $mc = $null; if ($try -eq 'default') { throw } }   # this mic or camera has no raw mode
                }
                # the second camera: its own capture, same mic. A failure here never costs the main camera.
                $cam2 = 'no'
                if ($name2) {
                    $camB = $cams | Where-Object { $_.Name -eq $name2 -and $_.Id -ne $cam.Id } | Select-Object -First 1
                    if ($camB) {
                        try {
                            $sB = New-Object Windows.Media.Capture.MediaCaptureInitializationSettings
                            $sB.VideoDeviceId = $camB.Id
                            if ($s.AudioDeviceId) { $sB.AudioDeviceId = $s.AudioDeviceId }
                            $sB.StreamingCaptureMode = [Windows.Media.Capture.StreamingCaptureMode]::AudioAndVideo
                            $mcB = New-Object Windows.Media.Capture.MediaCapture
                            Wait-Act ($mcB.InitializeAsync($sB)); $cam2 = $camB.Name
                        } catch { if ($mcB) { $mcB.Dispose() }; $mcB = $null }
                    }
                }
                $reply = "ok init $($cam.Name) + $micLabel raw=$isRaw cam2=$cam2"
            }
            'ainit' {
                # podcast mode: the mic alone. 'raw' asks Windows to skip its own noise suppression and level pumping.
                Release-Cam
                $micName, $proc, $airName = $arg -split '\|'
                $dev = $null
                if ($micName) {
                    $dev = Find-Mic $micName
                    if (-not $dev) { throw "mic not connected: $micName" }
                }
                $isRaw = 'no'
                foreach ($try in $(if ($proc -eq 'raw') { 'raw', 'default' } else { , 'default' })) {
                    try { $mc = Open-Mic $dev ($try -eq 'raw'); if ($try -eq 'raw') { $isRaw = 'yes' }; break }
                    catch { if ($try -eq 'default') { throw } }   # this mic has no raw mode
                }
                $air = 'no'
                if ($airName) {
                    $airDev = Find-Mic $airName
                    if ($airDev -and (-not $dev -or $airDev.Id -ne $dev.Id)) {
                        try { $mc2 = Open-Mic $airDev $true; $air = 'yes' } catch { try { $mc2 = Open-Mic $airDev $false; $air = 'yes' } catch { $mc2 = $null } }
                    }
                }
                $reply = "ok ainit $(if ($dev) { $dev.Name } else { 'Windows default mic' }) level=$([math]::Round($mc.AudioDeviceController.VolumePercent)) raw=$isRaw air=$air"
            }
            'micvol' {
                if (-not $mc) { throw 'mic not open' }
                if ($arg) { if ($null -eq $volBefore) { $volBefore = $mc.AudioDeviceController.VolumePercent }; $mc.AudioDeviceController.VolumePercent = [single]$arg }
                $reply = "ok micvol $([math]::Round($mc.AudioDeviceController.VolumePercent))"
            }
            'start' {
                if (-not $mc) { throw 'camera not initialised' }
                $file = Get-StorageFile $arg
                $vq = if ($quality -eq '720') { [Windows.Media.MediaProperties.VideoEncodingQuality]::HD720p } else { [Windows.Media.MediaProperties.VideoEncodingQuality]::HD1080p }
                if ($arg -like '*.wav') {
                    $prof = Wav-Profile
                } else { $prof = [Windows.Media.MediaProperties.MediaEncodingProfile]::CreateMp4($vq) }
                $sw = [Diagnostics.Stopwatch]::StartNew()
                Wait-Act ($mc.StartRecordToStorageFileAsync($prof, $file))
                $recording = $true
                if ($mc2 -and $file.Path -like '*.wav') {
                    try {   # a failing second mic never costs the take
                        $airDir = Join-Path (Split-Path $file.Path) 'air'
                        New-Item -ItemType Directory -Force $airDir | Out-Null
                        $f2 = Get-StorageFile (Join-Path $airDir (Split-Path $file.Path -Leaf))
                        Wait-Act ($mc2.StartRecordToStorageFileAsync((Wav-Profile), $f2)); $rec2 = $true
                    } catch { $rec2 = $false }
                }
                if ($mcB -and $file.Path -like '*.mp4') {
                    try {   # a failing second camera never costs the take
                        $dirB = Join-Path (Split-Path $file.Path) 'cam2'
                        New-Item -ItemType Directory -Force $dirB | Out-Null
                        $fB = Get-StorageFile (Join-Path $dirB (Split-Path $file.Path -Leaf))
                        # the size this camera really delivers: asking a 720p camera for 1080p only blows the file up
                        $vp = $mcB.VideoDeviceController.GetMediaStreamProperties([Windows.Media.Capture.MediaStreamType]::VideoRecord)
                        $qB = if ($vp.Height -ge 1080 -and $quality -ne '720') { [Windows.Media.MediaProperties.VideoEncodingQuality]::HD1080p } else { [Windows.Media.MediaProperties.VideoEncodingQuality]::HD720p }
                        Wait-Act ($mcB.StartRecordToStorageFileAsync([Windows.Media.MediaProperties.MediaEncodingProfile]::CreateMp4($qB), $fB)); $recB = $true
                    } catch { $recB = $false }
                }
                $reply = "ok start $($sw.ElapsedMilliseconds) $($file.Path)"
            }
            'stop' {
                if ($mc -and $recording) { Wait-Act ($mc.StopRecordAsync()) }; $recording = $false
                if ($mc2 -and $rec2) { try { Wait-Act ($mc2.StopRecordAsync()) } catch {} }; $rec2 = $false
                if ($mcB -and $recB) { try { Wait-Act ($mcB.StopRecordAsync()) } catch {} }; $recB = $false
                $reply = 'ok stop'
            }
            'snap' {
                if (-not $mc) { throw 'camera not initialised' }
                $folder = Wait-Op ([Windows.Storage.StorageFolder]::GetFolderFromPathAsync((Split-Path $arg))) ([Windows.Storage.StorageFolder])
                $f = Wait-Op ($folder.CreateFileAsync((Split-Path $arg -Leaf), [Windows.Storage.CreationCollisionOption]::ReplaceExisting)) ([Windows.Storage.StorageFile])
                Wait-Act ($mc.CapturePhotoToStorageFileAsync([Windows.Media.MediaProperties.ImageEncodingProperties]::CreateJpeg(), $f))
                $reply = 'ok snap'
            }
            'snap2' {
                if (-not $mcB) { throw 'second camera not open' }
                $folder = Wait-Op ([Windows.Storage.StorageFolder]::GetFolderFromPathAsync((Split-Path $arg))) ([Windows.Storage.StorageFolder])
                $f = Wait-Op ($folder.CreateFileAsync((Split-Path $arg -Leaf), [Windows.Storage.CreationCollisionOption]::ReplaceExisting)) ([Windows.Storage.StorageFile])
                Wait-Act ($mcB.CapturePhotoToStorageFileAsync([Windows.Media.MediaProperties.ImageEncodingProperties]::CreateJpeg(), $f))
                $reply = 'ok snap2'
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
            'chkstart' {
                # sound check: record every mic at once, with and without Windows' processing, so one reading compares them all.
                #   chkstart <folder>|<mic;mic to test, empty = all but headsets>|<mic>=<level>   -> "ok chkstart <n>~<mic>~<raw|default>~<level>|..."
                # Headsets are left out unless named: opening one puts it in call mode.
                Release-Cam
                $dir, $extra, $lev = $arg -split '\|'
                $levMic, $levVal = if ($lev) { $i = $lev.LastIndexOf('='); $lev.Substring(0, $i); $lev.Substring($i + 1) }
                $only = @(); if ($extra) { $only = @($extra -split ';' | ForEach-Object { (Find-Mic $_).Id }) }
                $chk = @(); $n = 0; $desc = @()
                foreach ($dev in Get-Mics) {
                    if ($only.Count -gt 0) { if ($only -notcontains $dev.Id) { continue } }
                    elseif ($dev.Name -match '^(Headset|Hands-Free)|AirPods') { continue }
                    foreach ($mode in 'raw', 'default') {
                        $m = $null
                        try {
                            $m = Open-Mic $dev ($mode -eq 'raw'); $was = $m.AudioDeviceController.VolumePercent; $n++
                            if ($levMic -and (Find-Mic $levMic).Id -eq $dev.Id) { $m.AudioDeviceController.VolumePercent = [single]$levVal }
                            $f = Get-StorageFile (Join-Path $dir "chk_$n.wav")
                            Wait-Act ($m.StartRecordToStorageFileAsync((Wav-Profile), $f))
                            $desc += "$n~$($dev.Name)~$mode~$([math]::Round($m.AudioDeviceController.VolumePercent))"
                            $chk += , @($m, $was)
                        } catch { if ($m) { $m.Dispose() } }
                    }
                }
                if ($chk.Count -eq 0) { throw 'no microphone could be opened' }
                $reply = 'ok chkstart ' + ($desc -join '|')
            }
            'chkstop' {
                foreach ($c in $chk) { try { Wait-Act ($c[0].StopRecordAsync()) } catch {} }
                for ($i = $chk.Count - 1; $i -ge 0; $i--) { try { $chk[$i][0].AudioDeviceController.VolumePercent = $chk[$i][1] } catch {}; $chk[$i][0].Dispose() }
                $chk = @(); $reply = 'ok chkstop'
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
