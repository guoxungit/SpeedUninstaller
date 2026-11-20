
Set-Location $PSScriptRoot
& 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe' /nologo /target:winexe /codepage:65001 /platform:anycpu /r:System.Management.dll /r:Microsoft.CSharp.dll /r:Microsoft.VisualBasic.dll /win32icon:app.ico /win32manifest:app.manifest /out:极速卸载.exe Uninstaller.cs
if ($LASTEXITCODE -eq 0) {
  $size = [math]::Round((Get-Item '极速卸载.exe').Length/1KB, 1)
  Write-Output ("BUILD-OK  size=" + $size + " KB")
} else {
  Write-Output ("BUILD-FAIL  code=" + $LASTEXITCODE)
}
