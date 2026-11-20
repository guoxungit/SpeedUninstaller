
Stop-Process -Name '极速卸载' -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 600
Start-Process 'E:\极速卸载\极速卸载.exe'
Write-Output 'RELAUNCHED'
