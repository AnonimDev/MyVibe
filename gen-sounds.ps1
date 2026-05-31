# Generates clean, soft notification/call sounds as 44.1kHz 16-bit mono WAVs.
# Tones use sine waves with smooth attack/release envelopes to avoid clicks.
param([string]$OutDir = "src/ChatApp.Client/Resources/Raw")

$SampleRate = 44100

function New-Wav {
    param([float[]]$Samples, [string]$Path)
    $n = $Samples.Length
    $ms = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter($ms)
    $dataBytes = $n * 2
    $bw.Write([char[]]'RIFF'); $bw.Write([int](36 + $dataBytes))
    $bw.Write([char[]]'WAVE'); $bw.Write([char[]]'fmt '); $bw.Write([int]16)
    $bw.Write([int16]1); $bw.Write([int16]1)
    $bw.Write([int]$SampleRate); $bw.Write([int]($SampleRate * 2))
    $bw.Write([int16]2); $bw.Write([int16]16)
    $bw.Write([char[]]'data'); $bw.Write([int]$dataBytes)
    foreach ($s in $Samples) {
        $v = [int]([math]::Round($s * 32760))
        if ($v -gt 32767) { $v = 32767 } elseif ($v -lt -32768) { $v = -32768 }
        $bw.Write([int16]$v)
    }
    $bw.Flush()
    [System.IO.File]::WriteAllBytes($Path, $ms.ToArray())
    $bw.Dispose(); $ms.Dispose()
    Write-Host "wrote $Path ($n samples)"
}

# A single enveloped sine partial (with a soft 2nd harmonic for warmth).
function Tone {
    param([float[]]$Buf, [int]$Start, [double]$Freq, [double]$DurSec,
          [double]$Amp = 0.5, [double]$Attack = 0.008, [double]$Release = 0.12)
    $count = [int]($DurSec * $SampleRate)
    $aN = [math]::Max(1, [int]($Attack * $SampleRate))
    $rN = [math]::Max(1, [int]($Release * $SampleRate))
    for ($i = 0; $i -lt $count; $i++) {
        $idx = $Start + $i
        if ($idx -ge $Buf.Length) { break }
        $t = $i / $SampleRate
        # envelope: linear attack, full sustain, smooth cosine release
        $env = 1.0
        if ($i -lt $aN) { $env = $i / $aN }
        elseif ($i -gt ($count - $rN)) {
            $p = ($count - $i) / $rN
            $env = 0.5 - 0.5 * [math]::Cos([math]::PI * $p)
        }
        $w = 2 * [math]::PI * $Freq * $t
        $sample = [math]::Sin($w) + 0.18 * [math]::Sin(2 * $w)
        $Buf[$idx] = [float]($Buf[$idx] + $Amp * $env * $sample / 1.18)
    }
}

function Silence([double]$Sec) { return [int]($Sec * $SampleRate) }

if (-not (Test-Path $OutDir)) { New-Item -ItemType Directory -Path $OutDir | Out-Null }

# ---- message.wav: soft two-note "ding-dong" (gentle, ~0.45s) ----
$len = Silence 0.5
$buf = New-Object 'float[]' $len
Tone $buf (Silence 0.0) 880  0.16 0.42
Tone $buf (Silence 0.13) 1174 0.30 0.42
New-Wav $buf (Join-Path $OutDir 'message.wav')

# ---- private.wav: warmer, lower three-note rise for DMs (~0.55s) ----
$len = Silence 0.62
$buf = New-Object 'float[]' $len
Tone $buf (Silence 0.0)  587 0.14 0.40
Tone $buf (Silence 0.12) 784 0.14 0.40
Tone $buf (Silence 0.24) 988 0.30 0.44
New-Wav $buf (Join-Path $OutDir 'private.wav')

# ---- sent.wav: very short subtle high blip (~0.12s) ----
$len = Silence 0.16
$buf = New-Object 'float[]' $len
Tone $buf 0 1318 0.10 0.28 0.004 0.06
New-Wav $buf (Join-Path $OutDir 'sent.wav')

# ---- join.wav: friendly ascending two-tone (someone joined) ----
$len = Silence 0.4
$buf = New-Object 'float[]' $len
Tone $buf (Silence 0.0)  660 0.12 0.40
Tone $buf (Silence 0.10) 990 0.22 0.42
New-Wav $buf (Join-Path $OutDir 'join.wav')

# ---- leave.wav: descending two-tone (someone left) ----
$len = Silence 0.4
$buf = New-Object 'float[]' $len
Tone $buf (Silence 0.0)  784 0.12 0.40
Tone $buf (Silence 0.10) 523 0.22 0.42
New-Wav $buf (Join-Path $OutDir 'leave.wav')

# ---- ringtone.wav: warm incoming ring, two rings + gap, loops seamlessly ----
$len = Silence 3.0
$buf = New-Object 'float[]' $len
foreach ($off in 0.0, 0.4) {
    Tone $buf (Silence $off) 660 0.18 0.38 0.01 0.05
    Tone $buf (Silence ($off + 0.2)) 880 0.18 0.38 0.01 0.05
}
# (rest of buffer stays silent -> the pause before the loop repeats)
New-Wav $buf (Join-Path $OutDir 'ringtone.wav')

# ---- dialtone.wav: gentle outgoing pulse, loops (~2.5s) ----
$len = Silence 2.5
$buf = New-Object 'float[]' $len
Tone $buf (Silence 0.0) 480 0.45 0.30 0.02 0.2
Tone $buf (Silence 1.0) 440 0.45 0.30 0.02 0.2
New-Wav $buf (Join-Path $OutDir 'dialtone.wav')

Write-Host "Done."
