param(
    [Parameter(Mandatory)][string] $Sdk,
    [string] $Dll = "$PSScriptRoot\..\.build-local\bin\TxTools\Release\TxTools.dll"
)
# Offline selection tests. The SDK objects are markers only, never connected to a scene.
$ErrorActionPreference='Stop'
$null=[Reflection.Assembly]::LoadFrom("$Sdk\Tecnomatix.Engineering.dll")
$a=[Reflection.Assembly]::LoadFrom((Resolve-Path $Dll).Path)
$null=[Reflection.Assembly]::LoadFrom("$sdk\Tecnomatix.Engineering.Ui.dll")
$workspace=$a.GetType('TxTools.FenceBuilder.FenceEditWorkspace',$true)
$pick=$workspace.GetNestedType('Pick',[Reflection.BindingFlags]'NonPublic')
$filter=$workspace.GetMethod('FilterBox',[Reflection.BindingFlags]'Static,NonPublic')
$combine=$workspace.GetMethod('CombinePicks',[Reflection.BindingFlags]'Static,NonPublic')
$list=[Collections.Generic.List[int]].GetGenericTypeDefinition().MakeGenericType($pick)
$flags=[Reflection.BindingFlags]'Instance,NonPublic'
function New-FenceHits([string[]]$keys) {
    $hits=[Activator]::CreateInstance($list)
    foreach ($key in $keys) {
        $obj=[Activator]::CreateInstance($pick,$true)
        $pick.GetField('Key',$flags).SetValue($obj,$key)
        $field=$pick.GetField($(if($key.StartsWith('P')){'Post'}else{'Panel'}),$flags)
        $field.SetValue($obj,[Runtime.Serialization.FormatterServices]::GetUninitializedObject($field.FieldType))
        $hits.Add($obj)
    }
    return ,$hits
}
function Assert-FenceHits($hits,$expected) {
    $actual=($hits | ForEach-Object { $pick.GetField('Key',$flags).GetValue($_) }) -join ','
    if ($actual -ne $expected) { throw "Expected $expected but got $actual" }
}
$mixed=New-FenceHits @('M1','M2','P1','P2','P3','M3','M4')
$panels=$filter.Invoke($null,@($mixed,$true))
Assert-FenceHits $panels 'M1,M2,M3,M4'
Assert-FenceHits ($filter.Invoke($null,@($mixed,$false))) 'M1,M2,P1,P2,P3,M3,M4'
$posts=New-FenceHits @('P1','P2')
Assert-FenceHits ($filter.Invoke($null,@($posts,$true))) 'P1,P2'
$door=New-FenceHits @('P2','G1','P1')
Assert-FenceHits ($filter.Invoke($null,@($door,$true))) 'G1'
$old=New-FenceHits @('M3','M5')
Assert-FenceHits ($combine.Invoke($null,@($old,$panels,$true,$false))) 'M1,M2,M3,M4'
Assert-FenceHits ($combine.Invoke($null,@($old,$panels,$false,$false))) 'M3,M5,M1,M2,M4'
Assert-FenceHits ($combine.Invoke($null,@($old,$panels,$false,$true))) 'M5,M1,M2,M4'
$doubleClick=$workspace.GetMethod('DoubleClickSelection',[Reflection.BindingFlags]'Static,NonPublic')
Assert-FenceHits ($doubleClick.Invoke($null,@($panels[1],$panels,$old))) 'M1,M2,M3,M4'
Assert-FenceHits ($doubleClick.Invoke($null,@($old[1],$panels,$old))) 'M5'
Assert-FenceHits ($doubleClick.Invoke($null,@($posts[0],$posts,$old))) 'P1'
'Fence selection checks passed'

# Drawing uses the same viewer modifier state as selection.
$form=$a.GetType('TxTools.FenceBuilder.FenceBuilderForm',$true)
$flags=[Reflection.BindingFlags]'NonPublic,Static'
$allowed=$form.GetMethod('DrawingKeysAllowed',$flags)
$keys=$allowed.GetParameters()[0].ParameterType
foreach($key in 'None','Alt','Control','Shift','Alt, Control','Alt, Shift') {
    if($allowed.Invoke($null,@([Enum]::Parse($keys,$key))) -ne ($key -in 'None','Alt','Shift','Alt, Shift')) { throw "Unexpected modifier $key" }
}
$project=$form.GetMethod('ConstrainDrawingPoint',$flags)
$node=[Activator]::CreateInstance($a.GetType('TxTools.FenceBuilder.FencePathNode'),$true)
$node.X=100
$node.Y=200
$node.Z=50
foreach($case in @(@(800,400,800,200),@(-800,300,-800,200),@(200,900,100,900),@(200,-800,100,-800),@(400,500,400,200))){
    $p=[Tecnomatix.Engineering.TxVector]::new($case[0],$case[1],50)
    $q=$project.Invoke($null,@($node,$p,$true))
    if($q.X -ne $case[2] -or $q.Y -ne $case[3] -or $q.Z -ne 50){throw "Unexpected projection $q"}
    if(![object]::ReferenceEquals($project.Invoke($null,@($node,$p,$false)),$p)){throw 'Free drawing changed'}
    if(![object]::ReferenceEquals($project.Invoke($null,@($null,$p,$true)),$p)){throw 'First point changed'}
}
'Fence Alt drawing checks passed'

$length=$form.GetMethod('PointAtLength',$flags)
$start=[Tecnomatix.Engineering.TxVector]::new(100,200,50)
foreach($case in @(@(3,4,600,800),@(-3,-4,-600,-800),@(0,20,0,1000),@(-15,0,-1000,0))) {
    $end=[Tecnomatix.Engineering.TxVector]::new((100+$case[0]),(200+$case[1]),50)
    $q=$length.Invoke($null,@($start,$end,[double]1000))
    if([Math]::Abs($q.X-100-$case[2]) -gt 1e-6 -or [Math]::Abs($q.Y-200-$case[3]) -gt 1e-6 -or $q.Z -ne 50) {
        throw 'Incorrect typed distance'
    }
}
$path=[Activator]::CreateInstance($a.GetType('TxTools.FenceBuilder.FencePath'),$true)
$path.Nodes.Add($node)
$path.IsClosed=$true
$snapshot=$form.GetMethod('ClonePath',$flags).Invoke($null,@($path))
$path.Nodes.Clear()
$path.IsClosed=$false
if(!$snapshot.IsClosed -or $snapshot.Nodes.Count -ne 1){throw 'Drawing snapshot mutated'}
'Fence dimension and draft checks passed'

# Exercise the real category filter without creating a PS grid or any scene objects.
$flags=[Reflection.BindingFlags]'Instance,NonPublic'
$testEditor=[Runtime.Serialization.FormatterServices]::GetUninitializedObject($workspace)
$selector=[System.Windows.Forms.ComboBox]::new()
try {
    $selector.Items.AddRange([object[]]@('All','Mesh','Post','Gate'))
    $workspace.GetField('_filter',$flags).SetValue($testEditor,$selector)
    $filtered=$workspace.GetMethod('FilterHits',$flags)
    $mixed=New-FenceHits @('G1','P1','M1','M2','P2')
    foreach($hit in $mixed) {
        $panel=$pick.GetField('Panel',$flags).GetValue($hit)
        if($null -eq $panel) {continue}
        $data=[Activator]::CreateInstance($a.GetType('TxTools.FenceBuilder.FencePanelData'),$true)
        $data.IsGate=$pick.GetField('Key',$flags).GetValue($hit).StartsWith('G')
        $panel.GetType().GetProperty('Data',$flags).SetValue($panel,$data)
    }
    foreach($index in 1,2,3){
        $selector.SelectedIndex=$index
        Assert-FenceHits ($filtered.Invoke($testEditor,@(,$mixed))) @('','M1,M2','P1,P2','G1')[$index]
    }
} finally {
    $selector.Dispose()
    [GC]::SuppressFinalize($testEditor)
}
'Fence category checks passed'
