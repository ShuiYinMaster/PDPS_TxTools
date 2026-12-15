param([string]$Bin, [string]$Sdk)
$ErrorActionPreference='Stop'
[void][Reflection.Assembly]::LoadFrom((Join-Path $Bin 'Newtonsoft.Json.dll'))
[void][Reflection.Assembly]::LoadFrom((Join-Path $Sdk 'Tecnomatix.Engineering.dll'))
$assembly=[Reflection.Assembly]::LoadFrom((Join-Path $Bin 'TxTools.dll'))
function New-PluginInput([string]$Json) { return ,([Newtonsoft.Json.Linq.JObject]::Parse($Json)) }
$registry=[TxTools.Agent.Core.ToolRegistry]::new()
$preview=[TxTools.Agent.Tools.PreviewWeldDuplicatesTool]::new()
$registry.Register($preview)
$registry.Register([TxTools.Agent.Tools.InspectSelectedLinkageTool]::new())
$open=[TxTools.Agent.Tools.OpenPluginTool]::new()
$catalog=[Activator]::CreateInstance($assembly.GetType('TxTools.Agent.Tools.PluginCatalogTool'),[Reflection.BindingFlags]'Instance,NonPublic',$null,@($registry),$null)
$plugins=($catalog.Execute((New-PluginInput '{}')) | ConvertFrom-Json).plugins
$ids=@($plugins | Where-Object can_open | ForEach-Object id)
if ($ids.Count -ne 17 -or $plugins.Count -ne 18 -or $open.IsReadOnly) {throw 'catalog'}
if (Compare-Object $ids @((($open.InputSchema.ToString() | ConvertFrom-Json).properties.id.enum))) {throw 'enum'}
$details=($catalog.Execute((New-PluginInput '{"exact_id":"weld_import"}')) | ConvertFrom-Json).plugins
if ($details.Count -ne 1 -or !$details[0].related_tools[0].input_schema.properties.points) {throw 'schema'}
foreach ($json in @('{"id":"invalid"}','{"id":"device_z"}','{"id":"path","extra":1}')) {
 if ($open.Execute((New-PluginInput $json)) -notlike 'Error:*') {throw 'open'}
}
$result=$preview.Execute((New-PluginInput '{"points":[[0,0,0],[0,0,1],[0,0,3]],"tolerance_mm":1}')) | ConvertFrom-Json
if ($result.kept -ne 2 -or $result.duplicates[0].index -ne 1 -or $result.duplicates[0].kept_index -ne 0) {throw 'matches'}
foreach ($json in @('{}','{"points":[[0,0,0]],"tolerance_mm":0}','{"points":[[0,0]],"tolerance_mm":1}')) {
 if ($preview.Execute((New-PluginInput $json)) -notlike 'Error:*') {throw 'validation'}
}
'Plugin smoke tests passed'
$weld=[Activator]::CreateInstance($assembly.GetType('TxTools.Agent.Tools.PreviewWeldImportTool'),$true)
$apply=[Activator]::CreateInstance($assembly.GetType('TxTools.Agent.Tools.ApplyWeldImportTool'),[Reflection.BindingFlags]'Instance,NonPublic',$null,@($weld),$null)
$registry.Register($weld)
$registry.Register($apply)
$details=($catalog.Execute((New-PluginInput '{"exact_id":"weld_import"}')) | ConvertFrom-Json).plugins
if ($details[0].related_tools.Count -ne 3 -or $apply.IsReadOnly -or !$weld.IsReadOnly) {throw 'weld registration'}
$points='{"mode":"validate","points":[{"name":"A","xyz_mm":[-1,0,3]},{"name":"B","xyz_mm":[-1,0,3.01]}]}'
$report=$weld.Execute((New-PluginInput $points)) | ConvertFrom-Json
if ($report.near_count -ne 1 -or $report.min_mm[0] -ne -1 -or $report.max_mm[2] -ne 3.01 -or $report.plan_id) {throw 'preview'}
foreach($bad in @($points.Replace('"B"','"a"'),$points.Replace('3.01','"3"'),$points.Replace('validate','refresh_all'),$points.Replace('validate','other'),$points.Replace('"points":','"file_id":"x","points":'))) {
    if ($weld.Execute((New-PluginInput $bad)) -notlike 'Error:*') {throw 'unexpected acceptance'}
}
if ($apply.Execute((New-PluginInput '{"plan_id":"invalid"}')) -notlike 'Error:*') {throw 'missing preview'}
# Supply an isolated upload record in this test process. Do not touch real conversations.
[TxTools.Agent.Core.AgentContext]::ConvIdProvider = [Func[string]]{ 'test' }
$files=[TxTools.Agent.Core.UploadStore].GetField('_byId',[Reflection.BindingFlags]'NonPublic,Static').GetValue($null)
$file=[TxTools.Agent.Core.UploadedFile]::new()
$file.ConvId='test'
$file.Extension='.csv'
$file.LocalPath=Join-Path ([IO.Path]::GetTempPath()) (([guid]::NewGuid().ToString())+'.csv')
$files['test_id']=$file
$request=New-PluginInput '{"mode":"validate","file_id":"test_id"}'
try {
    [IO.File]::WriteAllText($file.LocalPath,"Name,X,Y,Z,Unit`nP1,1,2,3,cm`nP2,0,0,2,m")
    $csv=$weld.Execute($request) | ConvertFrom-Json
    if ($csv.total -ne 2 -or $csv.max_mm[2] -ne 2000 -or $csv.sample[0].xyz_mm[0] -ne 10) {throw 'unit conversion'}
    [IO.File]::WriteAllText($file.LocalPath,"Name,X,Y,Z`n,1,2,3`nB,1,2,3")
    if ($weld.Execute($request) -notlike 'Error:*') {throw 'missing name'}
    $file.ConvId='other'
    [IO.File]::WriteAllText($file.LocalPath,"Name,X,Y,Z`nA,1,2,3")
    if ($weld.Execute($request) -notlike 'Error:*') {throw 'conversation isolation'}
} finally {
    [IO.File]::Delete($file.LocalPath)
    [void]$files.Remove('test_id')
    [TxTools.Agent.Core.AgentContext]::ConvIdProvider=$null
}
'Weld import offline tests passed'
$link=[Activator]::CreateInstance($assembly.GetType('TxTools.Agent.Tools.PreviewLinkageTool'),$true)
$commit=[Activator]::CreateInstance($assembly.GetType('TxTools.Agent.Tools.ApplyLinkageTool'),[Reflection.BindingFlags]'Instance,NonPublic',$null,@($link),$null)
$registry.Register($link)
$registry.Register($commit)
$details=($catalog.Execute((New-PluginInput '{"exact_id":"linkage"}')) | ConvertFrom-Json).plugins
if ($details[0].related_tools.Count -ne 3 -or $commit.IsReadOnly -or !$link.IsReadOnly) {throw 'linkage registry'}
$model='{"mode":"validate","joints":[
 {"name":"A","parent":"base","type":"R","body_ids":["a1"],"pivot_mm":[0,0,0],"axis":[0,0,1],"limits":[-90,180]},
 {"name":"B","parent":"A","type":"R","body_ids":["b1"],"pivot_mm":[25,0,0],"axis":[0,0,1],"driver":"A","ratio":-2},
 {"name":"C","parent":"B","type":"P","body_ids":["c1"],"pivot_mm":[0,0,0],"axis":[1,0,0],"limits":[0,75]}]}'
$report=$link.Execute((New-PluginInput $model)) | ConvertFrom-Json
if (!$report.structure_valid -or $report.scene_checked -or $report.links -ne 4 -or $report.plan_id -or
    $report.formulas[0].formula -ne '(-2)*T(A)' -or [Math]::Abs($report.native_limits_rad_or_mm[0].Limits[1]-[Math]::PI) -gt 1e-9 -or
    $report.native_limits_rad_or_mm[2].Limits[1] -ne 75) {throw 'linkage units or formula'}
foreach($bad in @($model.Replace('"b1"','"a1"'),$model.Replace('"driver":"A"','"driver":"B"'),
    $model.Replace('"parent":"A"','"parent":"C"'),$model.Replace('[0,0,1]','[0,0,0]'),
    $model.Replace('[-90,180]','[1,90]'),$model.Replace('"ratio":-2','"ratio":0'),
    $model.Replace('"name":"B"','"name":"a"'),$model.Replace('"type":"R","body_ids":["b1"]','"type":"P","body_ids":["b1"]'))) {
    if ($link.Execute((New-PluginInput $bad)) -notlike 'Error:*') {throw "invalid linkage accepted $bad"}
}
if ($commit.Execute((New-PluginInput '{"plan_id":"invalid","change":{}}')) -notlike 'Error:*') {throw 'missing linkage plan'}
'Linkage offline tests passed'
$compare=$commit.GetType().GetMethod('SameSummary',[Reflection.BindingFlags]'Static,NonPublic')
$expected=New-PluginInput '{"mode":"limits","before":[-90.0,90.0],"after":[0.0,45.0]}'
$actual=New-PluginInput '{"mode":"limits","before":[-90,90],"after":[0,45]}'
if (!$compare.Invoke($null,@($actual,$expected))) {throw 'integer round trip'}
$altered=New-PluginInput '{"mode":"limits","before":[-90,90],"after":[0,46]}'
if ($compare.Invoke($null,@($altered,$expected))) {throw 'changed limits accepted'}
'Linkage approval scope tests passed'
$flags=[Reflection.BindingFlags]'Static,NonPublic'
$ctor=[Reflection.BindingFlags]'Instance,NonPublic'
$workflow=[Activator]::CreateInstance($assembly.GetType('TxTools.Agent.Tools.PreviewWeldWorkflowTool'),$true)
$write=[Activator]::CreateInstance($assembly.GetType('TxTools.Agent.Tools.ApplyWeldWorkflowTool'),$ctor,$null,@($workflow),$null)
$status=[Activator]::CreateInstance($assembly.GetType('TxTools.Agent.Tools.WeldWorkflowResultTool'),$ctor,$null,@($workflow),$null)
foreach ($tool in @($workflow,$write,$status)) { $registry.Register($tool) }
if (!$workflow.IsReadOnly -or $write.IsReadOnly -or !$status.IsReadOnly) {throw 'workflow privileges'}
foreach ($plugin in @('weld_group','weld_allocate','path','weld_matrix')) {
    $body=New-PluginInput ('{"exact_id":"'+$plugin+'"}')
    $found=($catalog.Execute($body) | ConvertFrom-Json).plugins[0].related_tools
    if ($found.Count -ne 3 -or $found.name -notcontains 'apply_weld_workflow') {throw "workflow catalog $plugin"}
}
if ($write.Execute((New-PluginInput '{"plan_id":"invalid","scope":{}}')) -notlike 'Error:*') {throw 'no workflow plan'}
if ($status.Execute((New-PluginInput '{"plan_id":"missing"}')) -notlike 'Error:*') {throw 'no workflow result'}
$cancel=[Threading.CancellationTokenSource]::new()
$cancel.Cancel()
if ($workflow.Execute((New-PluginInput '{}'),$cancel.Token) -notlike 'Error:*') {throw 'cancel'}
$cancel.Dispose()
$requestType=$assembly.GetType('TxTools.Agent.Tools.WeldWorkflowRequest')
$inputs=@(
 '{"mode":"group","operation_ids":["op"],"target_id":"parent"}',
 '{"mode":"group","operation_ids":["op"],"target_id":"parent","part_root_id":"p","station_ids":["station"]}',
 '{"mode":"map","operation_ids":["op"],"reference_ids":["ref"],"tolerance_mm":2}',
 '{"mode":"assign","operation_ids":["op"],"robot_ids":["r1","r2"]}',
 '{"mode":"assign_path","operation_ids":["op"],"robot_ids":["r1"],"lock_last":0}',
 '{"mode":"order","operation_ids":["op"],"lock_first":2}',
 '{"mode":"audit","operation_ids":["op"]}',
 '{"mode":"path","operation_ids":["op"]}',
 '{"mode":"order_path","operation_ids":["op"]}')
foreach ($json in $inputs) {
    $inputObject=New-PluginInput $json
    [void][Activator]::CreateInstance($requestType,$ctor,$null,(,$inputObject),$null)
}
foreach ($json in @('{}','{"mode":"audit","operation_ids":["a","a"]}', '{"mode":"order","operation_ids":["a"],"lock_first":0}',
    '{"mode":"map","operation_ids":["a"],"reference_ids":["a"],"tolerance_mm":2}',
    '{"mode":"group","operation_ids":["a"],"target_id":"b","part_root_id":"p"}',
    '{"mode":"path","operation_ids":["a"],"ignore_collision":true}',
    '{"mode":"assign_path","operation_ids":["a"],"robot_ids":[]}')) {
    $inputObject=New-PluginInput $json
    $invalid=$false
    try { [void][Activator]::CreateInstance($requestType,$ctor,$null,(,$inputObject),$null) }
    catch { $invalid=$true }
    if (!$invalid) {throw "bad parameters accepted $json"}
}
$engine=$assembly.GetType('TxTools.Agent.Tools.WeldScheduling')
$eligible=[bool[,]]::new(4,2)
$eligible[0,0]=$true
$eligible[0,1]=$true
$eligible[1,0]=$true
$eligible[2,0]=$true
$eligible[2,1]=$true
$chosen=$engine.GetMethod('Balance',$flags).Invoke($null,@($eligible,[int[]]@(6,8,4,10)))
if (($chosen -join ',') -ne '1,0,1,-1') {throw 'ineligible robot or poor load balance'}
$pathCheck=$engine.GetMethod('PathPassed',$flags)
$pathReport=[TxTools.AutoPathPlanner.PlanningReport]::new()
$pathReport.OperationCount=1
$pathReport.WeldCount=4
if ($pathCheck.Invoke($null,@($pathReport,4))) {throw 'unverified path'}
$pathReport.PlaybackVerifiedOperations=1
if (!$pathCheck.Invoke($null,@($pathReport,4))) {throw 'valid playback'}
foreach($key in @('PreparedOnlyOperations','FailedSegments','FailedPathGroups')) {
    $pathReport.$key=1
    if ($pathCheck.Invoke($null,@($pathReport,4))) {throw "partial path $key"}
    $pathReport.$key=0
}
if ($pathCheck.Invoke($null,@($pathReport,5))) {throw 'wrong weld count'}
$sort=$engine.GetMethod('Order',$flags)
$random=[Random]::new(1215)
foreach ($n in 2..26) {
    $values=@(foreach ($i in 0..($n-1)) { $random.Next(1000) })
    if ($n -eq 4) { $values=@(0,9,1,10) }
    $cost=[double[,]]::new($n,$n)
    for ($i=0;$i -lt $n;$i++) { for ($j=0;$j -lt $n;$j++) { $cost[$i,$j]=[Math]::Abs($values[$i]-$values[$j]) } }
    $call=@($cost,1,1,0.0,0.0)
    $order=$sort.Invoke($null,$call)
    if ($order[0] -ne 0 -or $order[-1] -ne $n-1 -or ($order | Sort-Object -Unique).Count -ne $n -or $call[4] -gt $call[3]) { throw "order invariants $n" }
    if ($n -eq 4 -and $call[4] -ne 10) {throw 'short route optimum'}
}
if ([TxTools.Agent.Harness.TxAgentToolAdapter]::ClassifyInlineFailure('{"complete":false}','apply_weld_workflow') -ne 'partial') {throw 'partial report handling'}
'Workflow tests passed: requests, approvals, balance, cancellation, 25 order matrices and playback gates'
$inputObject=New-PluginInput '{"mode":"collision_sets","operation_ids":["op"],"robot_ids":["r1"]}'
[void][Activator]::CreateInstance($requestType,$ctor,$null,(,$inputObject),$null)
$references=[Collections.Generic.List[TxTools.WeldSpotAllocator.OpData]]::new()
$targets=[Collections.Generic.List[TxTools.WeldSpotAllocator.OpData]]::new()
$references.Add([TxTools.WeldSpotAllocator.OpData]::new())
$targets.Add([TxTools.WeldSpotAllocator.OpData]::new())
foreach ($x in 1..3) {
    $a=[TxTools.WeldSpotAllocator.SpotData]::new()
    $a.Name="P$x"
    $a.Position=[double[]]@(($x*10),0,0)
    $references[0].Spots.Add($a)
    $b=[TxTools.WeldSpotAllocator.SpotData]::new()
    $b.Name="p$x"
    $b.Position=[double[]]@(($x*10+1),0,0)
    $targets[0].Spots.Insert(0,$b)
}
$settings=[TxTools.WeldSpotAllocator.MatchSettings]::new()
$settings.ByName=$true
$settings.MaxDistMm=1
function New-TestMapping {
    [TxTools.WeldSpotAllocator.SpotMatchEngine]::Build('NewSpot',$references,$targets,$settings,'None',$false,$false,$false,$false,$null)
}
$matched=New-TestMapping
if ($matched.TotalMatches -ne 3 -or $matched.ConsumeTargets -or $matched.OpMatches[0].Matches[0].Target.Name -ne 'p1') {throw 'map order or copy policy'}
$settings.MaxDistMm=0.5
if ((New-TestMapping).TotalMatches -ne 0) {throw 'outside map tolerance'}
$settings.MaxDistMm=1
$targets[0].Spots[0].Name='different'
if ((New-TestMapping).TotalMatches -ne 2) {throw 'map name constraint'}
$rrt=[TxTools.AutoPathPlanner.RrtPlanner]::new(1215)
$rrt.StepSize=20
$rrt.EdgeCheckResolution=2
$rrt.IsStateFree=[Func[TxTools.AutoPathPlanner.Vec3,bool]]{param($point) $point.Length() -gt 35}
$start=[TxTools.AutoPathPlanner.Vec3]::new(-100,0,0)
$goal=[TxTools.AutoPathPlanner.Vec3]::new(100,0,0)
$bounds=[TxTools.AutoPathPlanner.Aabb]::FromPoints($start,$goal).Inflate(100,100,100)
if ($rrt.IsEdgeFree($start,$goal)) {throw 'obstacle detection'}
$trajectory=$rrt.Plan($start,$goal,$bounds)
if ($trajectory.Count -lt 3 -or $trajectory[0].X -ne -100 -or $trajectory[-1].X -ne 100) {throw 'RRT detour'}
for ($i=1;$i -lt $trajectory.Count;$i++) {
    if (!$rrt.IsEdgeFree($trajectory[$i-1],$trajectory[$i])) {throw 'RRT segment'}
}
$rrt.ShouldAbort=[Func[bool]]{ $true }
if ($null -ne $rrt.Plan($start,$goal,$bounds)) {throw 'RRT cancellation'}
'Reference matching, tolerance and synthetic RRT detour tests passed'
