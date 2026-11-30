param([string]$Pdf = "$PSScriptRoot/cases/gesture-lab.pdf", [int[]]$Pages = @(1, 3, 4))
$ErrorActionPreference = 'Stop'
$cache = Join-Path $PSScriptRoot '../.tools'
$exe = Join-Path $cache 'poppler/poppler-26.09.0/Library/bin/pdftoppm.exe'
if (!(Test-Path -LiteralPath $exe)) {
    New-Item -ItemType Directory -Force $cache | Out-Null
    $archive = Join-Path $cache 'poppler-26.09.zip'
    Invoke-WebRequest 'https://github.com/oschwartz10612/poppler-windows/releases/download/v26.09.0-0/Release-26.09.0-0.zip' -OutFile $archive
    if ((Get-FileHash $archive -Algorithm SHA256).Hash -ne '7A6F256A0DDF7536182246A5733331BF4677CBCC34F4663774947AD34556C8D0') {
        throw 'Unexpected Poppler archive checksum.'
    }
    Expand-Archive -LiteralPath $archive -DestinationPath "$cache/poppler" -Force
}
$output = Join-Path $PSScriptRoot 'reference'
New-Item -ItemType Directory -Force $output | Out-Null
foreach ($page in $Pages) {
    $stem = '{0}-p{1:d2}' -f [IO.Path]::GetFileNameWithoutExtension($Pdf), $page
    & $exe -cropbox -f $page -l $page -singlefile -r 96 -png $Pdf (Join-Path $output $stem)
    if ($LASTEXITCODE -ne 0) { throw "Poppler failed on page $page." }
}
