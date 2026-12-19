param(
    [string]$Model = 'D:\Downloads\Qwen3-ASR-1.7B',
    [string]$Engines = 'C:\Tools\CapsWriter-Offline\core\server\engines',
    [string]$Install = 'D:\Tools\RemoteBuddy'
)
$ErrorActionPreference = 'Stop'
$python = Join-Path (Split-Path (Get-Command python.exe).Source) "pythonw.exe"
if (!(Test-Path -LiteralPath $python)) { throw "Missing $python" }
$worker = Join-Path $Install 'qwen-worker.py'
foreach ($file in @("$Model\qwen3_asr_llm.gguf","$Model\qwen3_asr_encoder_frontend.onnx","$Model\qwen3_asr_encoder_backend.onnx","$Engines\llama\bin\llama.dll","$Engines\qwen_asr_gguf\inference\asr.py")) {
    if (!(Test-Path -LiteralPath $file)) { throw "Missing $file" }
}
Copy-Item -LiteralPath "$PSScriptRoot\worker.py" -Destination $worker
$argsText = '-I -B -X utf8 "{0}" "$(Arg0)" "{1}" "{2}"' -f $worker,$Engines,$Model
$action = New-ScheduledTaskAction -Execute $python -Argument $argsText -WorkingDirectory $Install
$principal = New-ScheduledTaskPrincipal -UserId ([Security.Principal.WindowsIdentity]::GetCurrent().Name) -LogonType Interactive -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([timespan]::Zero) -MultipleInstances Parallel -Hidden
Register-ScheduledTask -TaskName 'RemoteBuddy-QwenASR' -Principal $principal -Action $action -Settings $settings -Force | Out-Null
