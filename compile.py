# -*- coding: utf-8 -*-
# 生成编译脚本 compile.ps1（UTF-8 带 BOM，PowerShell 才能正确读中文）
ps = r'''
Set-Location $PSScriptRoot
& 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe' /nologo /target:winexe /codepage:65001 /platform:anycpu /r:System.Management.dll /r:Microsoft.CSharp.dll /r:Microsoft.VisualBasic.dll /win32icon:app.ico /win32manifest:app.manifest /out:极速卸载.exe Uninstaller.cs
if ($LASTEXITCODE -eq 0) {
  $size = [math]::Round((Get-Item '极速卸载.exe').Length/1KB, 1)
  Write-Output ("BUILD-OK  size=" + $size + " KB")
} else {
  Write-Output ("BUILD-FAIL  code=" + $LASTEXITCODE)
}
'''
with open(r"E:\极速卸载\compile.ps1", "w", encoding="utf-8-sig") as f:
    f.write(ps)
print("compile.ps1 written")
