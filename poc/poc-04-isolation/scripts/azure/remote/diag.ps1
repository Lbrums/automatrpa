# Ad hoc diagnostics: the start of the unhandled exception in the run output.
Select-String -Path C:\poc-results\run-stdout.txt -Pattern 'Unhandled|Exception:' | Select-Object -First 5 | ForEach-Object { $_.Line.Substring(0, [Math]::Min(400, $_.Line.Length)) }
