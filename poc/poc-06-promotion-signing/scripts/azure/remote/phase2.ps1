# PoC-06 phase 2 on each VM, as a production installation: ADR-010 validation item 7 across versions.
# Pins the public keys exported by every VM (2019, 2022, 2025, and their TPM keys) with the administrator's
# CLI and imports their packages through the core's service; then repetition, rotation and removal.
# The out-of-band fingerprint check is simulated: the fingerprint typed is the one the origin's CLI printed.
$VM = '{{VM}}'; $ResultsUrl = '{{RESULTS_URL}}'; $ExchangeUrl = '{{EXCHANGE_URL}}'
. C:\poc\scripts\common.ps1
$R = "C:\poc-results\$VM\phase2"; New-Item -ItemType Directory -Force $R | Out-Null
Log "phase 2 on $VM"
$pwA = Set-PocUser 'pocadm' $true
$x = 'C:\poc\xchg'; New-Item -ItemType Directory -Force $x | Out-Null
$names = foreach ($o in 'ws2019', 'ws2022', 'ws2025') { foreach ($k in 'k1', 'k2', 'tpm') { "pkg-$o-$k.zip"; "origin-$o-$k.json" } }
$got = 0
foreach ($n in $names) { try { Get-Blob $ExchangeUrl $n "$x\$n"; $got++ } catch { Log "missing $n" } }
Log "downloaded $got exchange files"

Remove-Item C:\poc\inst\prod -Recurse -Force -ErrorAction SilentlyContinue
Invoke-As pocadm $pwA $true "init --inst C:\poc\inst\prod --name prod-$VM --mode production" 'p2-init' | Out-Null
$results = @()
function Step($origin, $what, $text) {
  $j = $null; try { $j = $text | ConvertFrom-Json } catch { }
  $reason = if ($j.reason) { $j.reason } elseif ($j.error) { $j.error } elseif ($j.name) { 'pinned' } elseif ($j.removed) { 'removed' } else { 'unparsed' }
  $script:results += [ordered]@{ origin = $origin; step = $what; result = $reason; detail = "$($j.detail)" }
  Log "$origin $what -> $reason"
}
function Pin($origin, $keyFile, $label) {
  $k = Get-Content "$x\$keyFile" -Raw | ConvertFrom-Json
  $t = Invoke-As pocadm $pwA $true "origin add --inst C:\poc\inst\prod --file $x\$keyFile --name $origin --fingerprint $($k.keyId.Substring(7))" $label
  Step $origin "pin $keyFile" $t
  return $k.keyId
}
function Import($origin, $pkg, $label) { Step $origin "import $pkg" (Invoke-Service "import --inst C:\poc\inst\prod --package $x\$pkg" $label) }

foreach ($o in 'ws2019', 'ws2022', 'ws2025') {
  if (-not (Test-Path "$x\pkg-$o-k1.zip")) { Log "no packages from $o"; continue }
  Import "dev-$o" "pkg-$o-k1.zip" "p2-$o-before-pin"
  $k1 = Pin "dev-$o" "origin-$o-k1.json" "p2-$o-pin-k1"
  Import "dev-$o" "pkg-$o-k1.zip" "p2-$o-import-k1"
  Import "dev-$o" "pkg-$o-k1.zip" "p2-$o-reimport-k1"
  Import "dev-$o" "pkg-$o-k2.zip" "p2-$o-k2-before-pin"
  Pin "dev-$o" "origin-$o-k2.json" "p2-$o-pin-k2" | Out-Null
  Import "dev-$o" "pkg-$o-k2.zip" "p2-$o-import-k2"
  Step "dev-$o" "remove k1" (Invoke-As pocadm $pwA $true "origin remove --inst C:\poc\inst\prod --keyid $k1" "p2-$o-remove-k1")
  Import "dev-$o" "pkg-$o-k1.zip" "p2-$o-after-remove-k1"
  if (Test-Path "$x\pkg-$o-tpm.zip") {
    Pin "devtpm-$o" "origin-$o-tpm.json" "p2-$o-pin-tpm" | Out-Null
    Import "devtpm-$o" "pkg-$o-tpm.zip" "p2-$o-import-tpm"
  }
}
Invoke-As pocadm $pwA $true "versions --inst C:\poc\inst\prod" 'p2-versions' | Out-Null
$results | ConvertTo-Json -Depth 4 | Set-Content "$R\phase2.json"
Copy-Item C:\poc\inst\prod\audit.jsonl "$R\prod-audit.jsonl"
$R = "C:\poc-results\$VM"
Upload-Results 'phase2'
