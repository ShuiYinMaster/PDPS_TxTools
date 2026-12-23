// node tools/test-contact-atlas.cjs [path to TxTools.dll on Windows]
const path=require('node:path'),os=require('node:os'),cp=require('node:child_process');
const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
const read=f=>fs.readFileSync(path.join(__dirname,'..','TxRender',f),'utf8');
let view=read('View.html').split('<script>')[1].split('</script>')[0];
for (const [key,name] of Object.entries({RENDER_PIPELINE:'Pipeline',TIMELINE:'Timeline',WORKBENCH:'Workbench',ANIMATION:'Animation',SCENE_TREE:'SceneTree',SCENE_EFFECTS:'Effects'}))view=view.replace('/* '+key+' */',()=>read(name+'.js'));
new vm.Script(view);
const matrix=x=>[1,0,0,0,1,0,0,0,1,x,0,0];
const meshes=Array.from({length:5},(_,i)=>({first:i,count:1}));
const model={scene:{meshes,anchor:[0,0,0]},positions:Array.from({length:5},()=>[0,0,0,1,0,0,0,1,0]).flat(),
 canvas:{},frame:{hits:[]},isolated:false,renderState:{frame:{transforms:[0,10000,0,0,-10000].map(matrix)}},contact:new Uint8Array(5),
 contactWidth:5,contactHeight:1,contactLayers:1,gl:{texSubImage3D(){}},capturing:true,gapBytes:null,paintedFaces:[],hadClearance:false,
 add:(x,y)=>x.map((z,i)=>z+y[i]),sub:(x,y)=>x.map((z,i)=>z-y[i]),scale:(v,k)=>v.map(x=>x*k),
 draw(){},bestView(){return 0},labeledImage:(points,n)=>({points,n})};
vm.createContext(model);
for(const name of ['includesMesh','fit','uploadContacts','atlasShot']){
 const start=view.indexOf('function '+name+'('),end=view.indexOf('\n}',start);
 assert(start>=0 && end>=0);
 vm.runInContext(view.slice(start,end+2),model);
}
model.frame.transforms=model.renderState.frame.transforms.slice();
model.atlasShot({kind:'overview',indices:[0,2,3],points:[[0,0,0]]});
assert.deepEqual([...model.center],[.5,.5,0]);
const out=model.atlasShot({kind:'detail',index:7,site:{faces:[0,2],indices:[0,2],poses:[2,3].map(matrix),point:[2,0,0]}});
assert.equal(out.n,7);
assert.deepEqual([...model.center],[3,.5,0]);
assert.deepEqual([...model.contact],[255,0,255,0,0]);
assert.deepEqual(meshes.map((_,i)=>model.includesMesh(model.frame.pairs[0],i)),[true,false,true,false,false]);
assert.deepEqual(meshes.map((_,i)=>model.includesMesh({a:0,b:3},i)),[true,false,false,true,false]);
assert.equal(model.renderState.frame.transforms[0][9],0);
console.log('PASS bundled JS, isolated fitted geometry pair, member transforms, first-frame highlight, labels and current-frame filtering');
// Read the actual input and animation handlers, without a browser or live PS scene.
const timeline={querySelectorAll:()=>[],inert:false};
const main={inert:false}, controls={inert:false};
let nextPaint, pickCount=0;
Object.assign(model,{
    playing:true, producing:false, preview:null, capturing:false,
    selected:-1, focusIndex:-1, simClock:0, reachPoints:null, welds:[], playback:0,
    cameraPaint:0,restoreQuality:0,clearTimeout,performance,markMotion(){},expireWelds(){},
    requestAnimationFrame(fn){nextPaint=fn;return 1;},cancelAnimationFrame(){},
    describe(){},updateLegend(){},pick(){pickCount++;},$(){return timeline;},
    document:{querySelectorAll(q){
        if(q==='[inert]')return [main,controls,timeline,model.canvas].filter(e=>e.inert);
        return q.includes('body > main') ? [controls,main] : [controls];
    }}
});
Object.assign(model.canvas,{setPointerCapture(){},clientWidth:800,clientHeight:600});
vm.runInContext(view.slice(view.indexOf('const cameraState='),view.indexOf('function keyStatus')),model);
vm.runInContext(view.slice(view.indexOf('function applyKeys('),view.indexOf('function startPreview(')),model);
vm.runInContext(view.slice(view.indexOf('function basis('),view.indexOf('function includesMesh(')),model);
vm.runInContext(view.slice(view.indexOf('function moveCamera('),view.indexOf('function draw(')),model);
vm.runInContext(view.slice(view.indexOf('let drag;'),view.indexOf('function setIsolation(')),model);
const keyed={center:[3,2,1],yaw:.2,pitch:.4,zoom:2,radius:5,psBasis:[[1,0,0],[0,0,1],[0,-1,0]],at:0};
const f={frames:[{at:0,pose:model.frame.transforms}],index:0,events:[],event:0,keys:[keyed]};
model.preview={saved:model.lockView(true)};
assert(!main.inert && !model.canvas.inert && controls.inert);
model.renderAt(f,0);
assert.equal(model.zoom,2);
const mouse=(x,y,button=0)=>({clientX:x,clientY:y,button,pointerId:1,deltaY:-120,preventDefault(){}});
const canvas=model.canvas;
canvas.onpointerdown(mouse(0,0));canvas.onpointerup(mouse(0,0));
assert.equal(pickCount,0);
canvas.onpointerdown(mouse(0,0));canvas.onpointermove(mouse(40,20));canvas.onpointerup(mouse(40,20));
assert(model.preview.manual);
assert.notDeepEqual(model.psBasis,keyed.psBasis);
canvas.onwheel(mouse(0,0));
assert(model.zoom>2);
canvas.onpointerdown(mouse(0,0,2));canvas.onpointermove(mouse(20,20,2));canvas.onpointerup(mouse(20,20,2));
assert.notDeepEqual(model.center,keyed.center);
const before=vm.runInContext('JSON.stringify(cameraState())',model);
model.renderAt(f,.5);
assert.equal(vm.runInContext('JSON.stringify(cameraState())',model),before);
model.playing=false;model.endPreview();
assert.equal(vm.runInContext('JSON.stringify(cameraState())',model),before);
model.producing=true;
const saved=model.lockView(true);
assert(canvas.inert);
model.renderAt(f,0);
canvas.onwheel(mouse(0,0));
assert.equal(model.zoom,2);
assert.deepEqual(model.psBasis,keyed.psBasis);
model.unlockView(saved);
assert(!canvas.inert);
console.log('PASS playback camera takeover, rotate/pan/zoom, pause retention and video keyframes');
// Current-frame export uses the selected pair for all three views and restores the camera.
const shots=[];
model.frame={number:5,hits:[0,1,2,4],pairs:[{a:1,b:4,faces:[1,4]},{a:0,b:2,faces:[0,2]}],
    transforms:[0,10000,2,3,-10000].map(matrix)};
Object.assign(model,{producing:false,focusIndex:-1,capturing:false,selected:-1,
    gl:{...model.gl,getError:()=>0,NO_ERROR:0},send:()=>{},
    document:{createElement:()=>({getContext:()=>({fillRect(){},drawImage(){
        shots.push({pair:model.focusIndex,center:[...model.center],mask:[...model.contact]});
    }}),toDataURL:()=> 'data:image/png;base64,ok'})}});
for(const name of ['framePair','captureReport']){
    const start=view.indexOf('function '+name+'(');
    vm.runInContext(view.slice(start,view.indexOf('\n}',start)+2),model);
}
model.captureReport({frame:5,index:1});
assert.equal(shots.length,3);
assert.deepEqual(shots[0].center,[1.5,.5,0]);
for(const shot of shots){
    assert.equal(shot.pair,1);
    assert.deepEqual(shot.mask,[255,0,255,0,0]);
}
assert.equal(model.focusIndex,-1);
assert.equal(vm.runInContext('JSON.stringify(cameraState())',model),before);
console.log('PASS selected geometry pair in all current-frame shots and camera restore');
if(process.argv[2]){
    const framework=path.join(process.env.WINDIR,'Microsoft.NET','Framework64','v4.0.30319');
    const temp=fs.mkdtempSync(path.join(os.tmpdir(),'TxRender-test-'));
    const exe=path.join(temp,'ContactAtlasProbe.exe');
    try{
        cp.execFileSync(path.join(framework,'csc.exe'),['/nologo','/codepage:65001','/out:'+exe,
            '/r:'+path.join(framework,'WPF','PresentationCore.dll'),'/r:'+path.join(framework,'WPF','WindowsBase.dll'),
            path.join(__dirname,'ContactAtlasProbe.cs')],{stdio:'inherit',windowsHide:true});
        cp.execFileSync(exe,[path.resolve(process.argv[2])],{stdio:'inherit',windowsHide:true});
    }finally{
        if(fs.existsSync(exe))fs.unlinkSync(exe);
        fs.rmdirSync(temp);
    }
}
