# -*- coding: utf-8 -*-
# 关闭旧实例并启动新版
ps = r'''
Stop-Process -Name '极速卸载' -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 600
Start-Process 'E:\极速卸载\极速卸载.exe'
Write-Output 'RELAUNCHED'
'''
with open(r"E:\极速卸载\relaunch.ps1", "w", encoding="utf-8-sig") as f:
    f.write(ps)
print("ok")
