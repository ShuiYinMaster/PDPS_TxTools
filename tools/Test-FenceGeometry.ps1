param(
    [Parameter(Mandatory)][string] $Sdk,
    [string] $Dll = "$PSScriptRoot\..\.build-local\bin\TxTools\Release\TxTools.dll"
)
# Run in a fresh PowerShell process after compiling TxTools. No PS document is required.
$ErrorActionPreference = 'Stop'
$null = [Reflection.Assembly]::LoadFrom("$Sdk\Tecnomatix.Engineering.dll")
$plugin = [Reflection.Assembly]::LoadFrom((Resolve-Path $Dll).Path)
$instance = [Reflection.BindingFlags]'Instance,NonPublic'
$static = [Reflection.BindingFlags]'Static,NonPublic'
$gate = $plugin.GetType('TxTools.FenceBuilder.FenceDoubleGate', $true)
$span = $gate.GetNestedType('Span', [Reflection.BindingFlags]'NonPublic')
$kind = $plugin.GetType('TxTools.FenceBuilder.GateKind', $true)
$leaf = $span.GetMethod('Leaf', $instance)
$v = [Tecnomatix.Engineering.TxVector]
$ctor = $span.GetConstructors($instance)[0]
$placement = $plugin.GetType('TxTools.FenceBuilder.FencePlacement', $true)
$corner = $placement.GetNestedType('Corner', [Reflection.BindingFlags]'NonPublic')
$side = $placement.GetMethod('PlanSide', $static)
$fill = $placement.GetMethod('PlanGateEnd', $static)
$style = [Activator]::CreateInstance($plugin.GetType('TxTools.FenceBuilder.FenceParameters'))
function Read-FenceField($object, $name) {
    $object.GetType().GetField($name, $instance).GetValue($object)
}
function Assert-FenceValue($actual, $expected, $label) {
    if ($null -eq $actual -or [double]::IsNaN($actual) -or [Math]::Abs($actual - $expected) -gt 1e-6) {
        throw "$label expected $expected, received $actual"
    }
}
foreach ($sign in -1, 1) {
    $c = [Activator]::CreateInstance($corner, $true)
    $corner.GetField('Style', $instance).SetValue($c, $style)
    $corner.GetField('Origin', $instance).SetValue($c, $v::new(0,0,0))
    $corner.GetField('Axis', $instance).SetValue($c, $v::new($sign,0,0))
    foreach ($field in 'MovingGap','FixedGap') {
        $corner.GetField($field, $instance).SetValue($c, [double]35)
    }
    foreach ($distance in 0,10,143.7,152,500,143.7,0,-143.7,-152,-500) {
        $plan = $side.Invoke($null, @($c,$v::new(0,$distance,0),$v::new((-1000*$sign),0,0)))
        if ((Read-FenceField $plan Connect) -ne ([Math]::Abs($distance) -ge 152)) { throw "Side $sign $distance" }
        if (Read-FenceField $plan Connect) {
            Assert-FenceValue (Read-FenceField $plan BridgeEnd).Y ($distance - [Math]::Sign($distance)*35) 'Bridge end'
            Assert-FenceValue (Read-FenceField $plan Near).Y 0 'Neighbour'
        }
        $plan = $fill.Invoke($null, @($c,$v::new($distance,0,0)))
        if ((Read-FenceField $plan Connect) -ne ($distance*$sign -ge 152)) { throw "Gate end $sign $distance" }
    }
}
foreach ($mode in [Enum]::GetValues($kind)) {
    $n = @{Double=2; Sliding=2; Triple=3; Folding=4; SlideLeft=1; SlideRight=1}[$mode.ToString()]
    $parts = @{Double=19; Sliding=22; Triple=27; Folding=35; SlideLeft=14; SlideRight=14}[$mode.ToString()]
    Assert-FenceValue ($gate.GetMethod('PartCount',$static).Invoke($null,@($mode))) $parts 'Part count'
    foreach ($width in 800,3000,4321) {
        $door = $ctor.Invoke(@($v::new(0,0,80),$v::new($width,0,80),[double]40))
        $intervals = foreach ($i in 0..($n-1)) {
            $closed = $leaf.Invoke($door,@($mode,$i,$false))
            $open = $leaf.Invoke($door,@($mode,$i,$true))
            Assert-FenceValue $closed.Item3 $open.Item3 'Leaf width'
            Assert-FenceValue $open.Item1.Z 80 'Elevation'
            $half = $span.GetMethod('Pose',$instance).Invoke($door,@($mode,$i,[double]45))
            if ($mode.ToString() -like 'Slid*') {
                Assert-FenceValue $half.Item1.X (($closed.Item1.X+$open.Item1.X)/2) 'Slide midpoint'
                $rail = $span.GetMethod('TrackStart',$instance).Invoke($door,@([double]1800,$mode))
                if ($mode.ToString() -eq 'SlideLeft') {
                    Assert-FenceValue $rail.X (-$width) 'Left rail'
                    if ($open.Item1.X -ge 0) { throw 'Left door opens the wrong way' }
                }
                if ($mode.ToString() -eq 'SlideRight') {
                    Assert-FenceValue $rail.X 0 'Right rail'
                    if ($open.Item1.X -le $width) { throw 'Right door opens the wrong way' }
                }
                $tip = $open.Item1.X + $open.Item2.X*$open.Item3
                if ($tip -gt 1e-6 -and $tip -lt $width-1e-6) { throw 'Sliding leaf obstructs opening' }
            } else {
                Assert-FenceValue $half.Item2.Y $(if ($i -lt 2) { [Math]::Sqrt(0.5) } else { -[Math]::Sqrt(0.5) }) 'Intermediate angle'
                Assert-FenceValue $open.Item2.Y $(if ($i -lt 2) { 1 } else { -1 }) 'Fold direction'
            }
            $x = $closed.Item1.X
            [Math]::Min($x, ($x + $closed.Item2.X*$closed.Item3))
        }
        $sorted = @($intervals | Sort-Object)
        Assert-FenceValue $sorted[0] 44 'First hinge'
        Assert-FenceValue ($sorted[-1]+$closed.Item3) ($width-44) 'Last hinge'
        for ($j=1; $j -lt $n; $j++) {
            Assert-FenceValue ($sorted[$j]-$sorted[$j-1]-$closed.Item3) 12 'Meeting gap'
        }
    }
}
$split = $placement.GetMethod('FillSpans',$static)
foreach ($length in 82,999,1000,1001,2070,2071,5000) {
    $sections = @($split.Invoke($null,@($v::new(0,0,80), $v::new((0.6*$length),(-0.8*$length),80), $style)))
    $count = [Math]::Ceiling(($length+70)/1070)
    Assert-FenceValue $sections.Count $count 'Fill count'
    $width = ($length-($count-1)*70)/$count
    for ($i=0; $i -lt $count; $i++) {
        $a = $sections[$i].Item1
        $b = $sections[$i].Item2
        Assert-FenceValue ($b.X-$a.X) (0.6*$width) 'Fill width X'
        Assert-FenceValue ($b.Y-$a.Y) (-0.8*$width) 'Fill width Y'
        if ($i -lt $count-1) {
            Assert-FenceValue ($sections[$i].Item3.X-$b.X) 21 'Post centre'
            Assert-FenceValue ($sections[$i+1].Item1.Y-$b.Y) (-56) 'Post gap'
        } elseif ($null -ne $sections[$i].Item3) { throw 'Unexpected final post' }
    }
    Assert-FenceValue $b.X (0.6*$length) 'Fill end X'
    Assert-FenceValue $b.Y (-0.8*$length) 'Fill end Y'
}
$planCorner = $placement.GetMethod('PlanCorner',$static)
$corner.GetField('GateEnd', $instance).SetValue($c,$true)
foreach ($distance in 143.7,152,1070,1071,2140,2141,1070,0,-500) {
    $plan = $planCorner.Invoke($null,@($c,$v::new($distance,0,0)))
    $expected = if ($distance -lt 152) { 0 } else { [Math]::Ceiling($distance/1070) }
    $sections = @(Read-FenceField $plan Sections)
    Assert-FenceValue $sections.Count $expected 'Automatic gate fill'
}
$rotate = $plugin.GetType('TxTools.FenceBuilder.FencePanelEdit').GetMethod('Rotation',$static)
$pivot = $v::new(320,-450,80)
foreach ($degrees in -180,-90,-45,1,37.5,90,180) {
    $r = $rotate.Invoke($null,@($pivot,[double]$degrees))
    $point = $r.Transform($v::new(1320,-450,80))
    Assert-FenceValue $point.X (320+1000*[Math]::Cos($degrees*[Math]::PI/180)) 'Swing X'
    Assert-FenceValue $point.Y (-450+1000*[Math]::Sin($degrees*[Math]::PI/180)) 'Swing Y'
}
'Fence geometry checks passed'


$snap=$placement.GetMethod('SnapOffset',$static)
$lines=[Array]::CreateInstance($snap.GetParameters()[2].ParameterType.GetGenericArguments()[0],0)
foreach ($case in @(@(4,80,4,0),@(-12,80,-12,0),@(70,-6,0,-6),@(16,30,0,0),@(6,7,0,0))) {
    $points=[Tecnomatix.Engineering.TxVector[]]@($v::new(0,100,0),$v::new($case[0],$case[1],0))
    $arguments=@($v::new(0,0,0),$points,$lines,[double]15,$null)
    $shift=$snap.Invoke($null,$arguments)
    Assert-FenceValue $shift.X $case[2] 'Post snap X'
    Assert-FenceValue $shift.Y $case[3] 'Post snap Y'
}
$t=$lines.GetType().GetElementType()
$lines=[Array]::CreateInstance($t,1)
$lines[0]=[Activator]::CreateInstance($t,@($v::new(0,10,20),$v::new(0.6,0.8,0)))
$shift=$snap.Invoke($null,@($v::new(0,0,0),[Tecnomatix.Engineering.TxVector[]]@(),$lines,[double]15,$null))
Assert-FenceValue $shift.X (-4.8) 'Fence line projection X'
Assert-FenceValue $shift.Y 3.6 'Fence line projection Y'
'Fence snap checks passed'
