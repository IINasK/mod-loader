#requires -Version 7.2
# Read only by default. Only the two historical aliases produced by our build
# are eligible. Never infer eligibility from an extension, age or size alone.
[CmdletBinding(SupportsShouldProcess,ConfirmImpact='High')]
param([switch]$ExcluirDuplicados,[switch]$ProjetoPrincipal)
$ErrorActionPreference='Stop'
$project=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if($ProjetoPrincipal){
    $common=git -C $project rev-parse --path-format=absolute --git-common-dir
    if($LASTEXITCODE -ne 0 -or (Split-Path -Leaf $common) -ne '.git'){throw 'Repositório não identificado.'}
    $project=Split-Path -Parent $common
}
$root=Join-Path $project 'T'
function Assert-LocalDirectory([string]$Path) {
    $cursor=[IO.DirectoryInfo]::new($Path)
    while($cursor){
        if(!$cursor.Exists -or ($cursor.Attributes -band [IO.FileAttributes]::ReparsePoint)){throw "Pasta não local: $Path"}
        $cursor=$cursor.Parent
    }
}
Assert-LocalDirectory $root
$pairs=@{
    'IINasK.ModLoader-win-Setup.exe'='Mod-Loader-Setup.exe'
    'IINasK.ModLoader.Dev-dev-Setup.exe'='Mod-Loader-Dev-Setup.exe'
}
$pending=[Collections.Generic.Stack[string]]::new()
$pending.Push($root)
while($pending.Count){
    $folder=$pending.Pop()
    $git=[IO.Path]::Combine($folder,'.git')
    if([IO.File]::Exists($git) -or [IO.Directory]::Exists($git)){continue}
    foreach($child in [IO.DirectoryInfo]::new($folder).EnumerateDirectories()){
        if(!($child.Attributes -band [IO.FileAttributes]::ReparsePoint)){$pending.Push($child.FullName)}
    }
    if([IO.Path]::GetFileName($folder) -ne 'Release'){continue}
    foreach($pair in $pairs.GetEnumerator()){
        $old=Join-Path $folder $pair.Key
        $keep=Join-Path $folder $pair.Value
        if(![IO.File]::Exists($old) -or ![IO.File]::Exists($keep)){continue}
        Assert-LocalDirectory $folder
        $a=Get-Item -LiteralPath $old -Force
        $b=Get-Item -LiteralPath $keep -Force
        if(!$a.Length -or $a.Length -ne $b.Length -or (($a.Attributes -bor $b.Attributes) -band [IO.FileAttributes]::ReparsePoint)){continue}
        $saved=[IO.File]::Open($keep,'Open','Read','Read')
        try{
            $sha=(Get-FileHash -InputStream $saved -Algorithm SHA256).Hash
            if((Get-FileHash -LiteralPath $old -Algorithm SHA256).Hash -ne $sha){continue}
            $removed=$false
            if($ExcluirDuplicados -and $PSCmdlet.ShouldProcess($old,'Excluir instalador idêntico')){
                Assert-LocalDirectory $folder
                if(([IO.File]::GetAttributes($old) -band [IO.FileAttributes]::ReparsePoint) -or
                   (Get-FileHash -LiteralPath $old -Algorithm SHA256).Hash -ne $sha){throw 'O arquivo mudou.'}
                Remove-Item -LiteralPath $old -ErrorAction Stop
                $removed=$true
            }
            [pscustomobject]@{Duplicado=$old;Preservado=$keep;Bytes=$a.Length;SHA256=$sha;Excluido=$removed}
        }finally{$saved.Dispose()}
    }
}
