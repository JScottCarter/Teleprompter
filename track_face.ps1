# Face track for a take: Windows' built-in face detector (the same one recorder.ps1 uses) on a folder of frames.
#   powershell -File track_face.ps1 <frames folder> <out.json>
# Frames are named by their take frame number (prep_take.py writes them). Output: one entry per frame,
#   [{"f": 31, "x": .., "y": .., "w": .., "h": ..}, ...]  in frame pixels, the largest face; frames with no face
#   are left out.
param([string]$Frames, [string]$Out)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null = [Windows.Storage.StorageFile, Windows.Storage, ContentType = WindowsRuntime]
$null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics.Imaging, ContentType = WindowsRuntime]
$null = [Windows.Media.FaceAnalysis.FaceDetector, Windows.Media.FaceAnalysis, ContentType = WindowsRuntime]
$methods = [System.WindowsRuntimeSystemExtensions].GetMethods()
$asTaskOp = ($methods | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
    $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
function Wait-Op($op, [Type]$t) { $task = $asTaskOp.MakeGenericMethod($t).Invoke($null, @($op)); $task.Wait(-1) | Out-Null; $task.Result }

$fd = Wait-Op ([Windows.Media.FaceAnalysis.FaceDetector]::CreateAsync()) ([Windows.Media.FaceAnalysis.FaceDetector])
$files = Get-ChildItem -Path $Frames -Filter *.jpg | Sort-Object Name
$rows = New-Object System.Collections.Generic.List[string]
$n = 0
foreach ($file in $files) {
    $n++
    $sf = Wait-Op ([Windows.Storage.StorageFile]::GetFileFromPathAsync($file.FullName)) ([Windows.Storage.StorageFile])
    $stream = Wait-Op ($sf.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
    $dec = Wait-Op ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
    $bgra = Wait-Op ($dec.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
    $bmp = [Windows.Graphics.Imaging.SoftwareBitmap]::Convert($bgra, [Windows.Graphics.Imaging.BitmapPixelFormat]::Gray8)
    $faces = Wait-Op ($fd.DetectFacesAsync($bmp)) ([System.Collections.Generic.IList[Windows.Media.FaceAnalysis.DetectedFace]])
    $stream.Dispose(); $bmp.Dispose(); $bgra.Dispose()
    $best = $faces | Sort-Object { $_.FaceBox.Width * $_.FaceBox.Height } -Descending | Select-Object -First 1
    if ($best) {
        $b = $best.FaceBox
        $rows.Add(('{{"f": {0}, "x": {1}, "y": {2}, "w": {3}, "h": {4}}}' -f [int]$file.BaseName, $b.X, $b.Y, $b.Width, $b.Height))
    }
    if ($n % 40 -eq 0) { Write-Output ("FACE {0} of {1}" -f $n, $files.Count) }
}
[IO.File]::WriteAllText($Out, "[`n " + ($rows -join ",`n ") + "`n]`n")
Write-Output ("FACE found in {0} of {1} frames -> {2}" -f $rows.Count, $files.Count, $Out)
