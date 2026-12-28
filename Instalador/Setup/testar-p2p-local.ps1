#requires -Version 7.2
# Isolate each test. No backup, payload, clipboard content or connection data
# goes in the summary. Each run records ownership separately from its payload.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Aplicativo,
    [string]$Syncthing,
    [ValidateSet('p2p','p2p-ui','p2p-diagnostics','p2p-cleanup','p2p-clean','p2p-wan','p2p-network','p2p-sync','p2p-exact','p2p-lifecycle','p2p-engine','p2p-dialog-network','p2p-deferred','update-batch')]
    [string[]]$Testes=@('p2p','p2p-diagnostics','p2p-cleanup'),
    [ValidateRange(1,7200)][int]$LimiteSegundos=600
)
$ErrorActionPreference='Stop'
$base=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$common=git -C $base rev-parse --path-format=absolute --git-common-dir
if($LASTEXITCODE -ne 0 -or (Split-Path -Leaf $common) -ne '.git'){throw 'Repositório não identificado.'}
$project=Split-Path -Parent $common
$scratch=Join-Path $project 'T'
$evidence=Join-Path $project 'Auditoria'
function Assert-TestPath([string]$Path){
    $full=[IO.Path]::GetFullPath($Path)
    if(!$full.StartsWith($project+'\',[StringComparison]::OrdinalIgnoreCase)){throw 'Caminho externo ao projeto.'}
    for($item=$full;$item;$item=Split-Path -Parent $item){
        if([IO.File]::GetAttributes($item) -band [IO.FileAttributes]::ReparsePoint){throw 'Link no caminho de teste.'}
    }
}
foreach($dir in $scratch,$evidence){
    if(![IO.Directory]::Exists($dir)){throw "Crie a pasta local $dir antes de rodar a bateria."}
    Assert-TestPath $dir
}
$app=(Get-Item -LiteralPath $Aplicativo).FullName
Assert-TestPath $app
if($Syncthing){$Syncthing=(Get-Item -LiteralPath $Syncthing).FullName;Assert-TestPath $Syncthing}
$report=Join-Path $evidence 'p2p-testes-locais.json'
function Clear-TestRun([string]$Path){
    Assert-TestPath $Path
    $name=Split-Path -Leaf $Path
    if((Split-Path -Parent $Path) -ne $scratch -or $name -notmatch '^ml-[0-9a-f]{12}$'){return}
    $marker=Join-Path $Path '.p2p-run'
    if(![IO.File]::Exists($marker)){return}
    Assert-TestPath $marker
    $record=Get-Content -LiteralPath $marker -Raw|ConvertFrom-Json
    if($record.Run -ne $name -or $record.Owner -ne 'ModLoader.P2P.Tests.v1' -or !$record.Parent){return}
    if($record.Parent -ne $PID -and (Get-Process -Id $record.Parent -ErrorAction SilentlyContinue)){return}
    if($record.Child -and (Get-Process -Id $record.Child -ErrorAction SilentlyContinue)){return}
    # Syncthing owns a process job and references its private home in the command line.
    if(Get-CimInstance Win32_Process -Property ProcessId,CommandLine -ErrorAction Stop | Where-Object {
        $_.ProcessId -ne $PID -and $_.CommandLine -and $_.CommandLine.Contains($Path,[StringComparison]::OrdinalIgnoreCase)
    }){return}
    $queue=[Collections.Generic.Stack[string]]::new()
    $queue.Push($Path)
    while($queue.Count){
        foreach($child in [IO.DirectoryInfo]::new($queue.Pop()).EnumerateFileSystemInfos()){
            if($child.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Link em pasta de teste. Limpeza suspensa.'}
            if($child -is [IO.DirectoryInfo]){$queue.Push($child.FullName)}
        }
    }
    for($attempt=0;$attempt -lt 4;$attempt++){
        try{
            foreach($child in (Get-ChildItem -Force -LiteralPath $Path)){
                if($child.Name -eq '.p2p-run'){continue}
                Assert-TestPath $child.FullName
                Remove-Item -LiteralPath $child.FullName -Force -Recurse -ErrorAction Stop
            }
            Remove-Item -LiteralPath $marker -Force
            [IO.Directory]::Delete($Path)
            return
        }catch{if($attempt -eq 3){throw};Start-Sleep -Milliseconds 200}
    }
}
foreach($old in Get-ChildItem -LiteralPath $scratch -Directory -Filter 'ml-????????????'){
    try{Clear-TestRun $old.FullName}catch{Write-Warning "Revisar $($old.Name) antes de limpar."}
}
$results=@()
foreach($suite in $Testes){
    $network=$suite -notin 'p2p','p2p-ui','p2p-diagnostics','p2p-cleanup','update-batch'
    if($network -and !$Syncthing){throw 'Informe o Syncthing local para os testes de rede.'}
    $name='ml-'+[guid]::NewGuid().ToString('N').Substring(0,12)
    $folder=(New-Item -ItemType Directory -Path (Join-Path $scratch $name)).FullName
    Assert-TestPath $folder
    $owner=@{Run=$name;Owner='ModLoader.P2P.Tests.v1';Parent=$PID;Child=0}
    $marker=Join-Path $folder '.p2p-run'
    $owner|ConvertTo-Json|Set-Content -LiteralPath $marker
    $watch=[Diagnostics.Stopwatch]::StartNew()
    $code=-1
    try{
        $start=[Diagnostics.ProcessStartInfo]::new($app)
        $start.UseShellExecute=$false
        $start.CreateNoWindow=$true
        $start.WindowStyle='Hidden'
        $start.WorkingDirectory=$folder
        foreach($key in 'TEMP','TMP','TMPDIR'){$start.Environment[$key]=$folder}
        $start.ArgumentList.Add("--self-test-$suite")
        $start.ArgumentList.Add($folder)
        if($network){$start.ArgumentList.Add($Syncthing)}
        $process=[Diagnostics.Process]::Start($start)
        $owner.Child=$process.Id
        $owner|ConvertTo-Json|Set-Content -LiteralPath $marker
        if(!$process.WaitForExit($LimiteSegundos*1000)){
            $process.Kill($true)
            $process.WaitForExit()
            throw "Tempo excedido no teste $suite."
        }
        $code=$process.ExitCode
        if($code){throw "Falha no teste $suite (saída $code)."}
    }finally{
        try{Clear-TestRun $folder}catch{Write-Warning "Limpeza pendente em $name."}
        $results+=[pscustomobject]@{Teste=$suite;Saida=$code;Ms=$watch.ElapsedMilliseconds;Limpo=![IO.Directory]::Exists($folder)}
        if(Test-Path -LiteralPath $report){Assert-TestPath $report}
        ConvertTo-Json -InputObject $results|Set-Content -LiteralPath $report
        $results[-1]
    }
    if(!$results[-1].Limpo){throw "O teste $suite deixou uma pasta temporária em $name."}
}
