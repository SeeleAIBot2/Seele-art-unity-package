param(
    [string]$NodePath = "node",
    [string]$BridgeScriptPath = ""
)

if ([string]::IsNullOrWhiteSpace($BridgeScriptPath)) {
    $BridgeScriptPath = Join-Path $PSScriptRoot "bridge.js"
}

$resolvedBridgeScript = (Resolve-Path -LiteralPath $BridgeScriptPath).Path
$command = "`"$NodePath`" `"$resolvedBridgeScript`" `"%1`""
$keyPath = "HKCU\Software\Classes\seele-art-unity"

& reg.exe add $keyPath /ve /d "URL:Seele Art Unity" /f | Out-Null
& reg.exe add $keyPath /v "URL Protocol" /d "" /f | Out-Null
& reg.exe add "$keyPath\shell\open\command" /ve /d $command /f | Out-Null

Write-Host "Registered seele-art-unity:// protocol for current user."
