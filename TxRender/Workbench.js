let pickedEdge=0;
const optionIds='level finish exposure ground ao shadow contours aa lod fastPreview autoWeld sparks flash smoke indirect sunAngle sunHeight sunPower softness bulbPower bulbAngle bulbHeight bulbDistance photoSize samples sweep playRate fps movieSize'.split(' ');
function selectionFilter(hit){
    if(!hit)return null;
    switch($('level').value){
        case 'mesh':return m=>m===hit;
        case 'resource':return m=>m.owner===hit.owner;
        case 'root':return m=>m.group===hit.group;
        default:return null;
    }
}
function worldPoint(m,p){
    return [0,1,2].map(k=>m[k]*p[0]+m[k+3]*p[1]+m[k+6]*p[2]+m[k+9]);
}
function projectPoint(p){
    const [x,y]=basis(),v=sub(p,center),s=Math.min(canvas.width,canvas.height)*zoom/(2*radius);
    return [canvas.width/2+s*dot(v,x),canvas.height/2-s*dot(v,y)];
}
function trianglePoints(){
    const i=scene.meshes.findIndex(m=>selected>=m.first && selected<m.first+m.count);
    return [0,3,6].map(k=>worldPoint(frame.transforms[i],positions.subarray(9*selected+k,9*selected+k+3)));
}
function pickEdge(x,y){
    const points=trianglePoints().map(projectPoint), click=[x+.5,canvas.height-y-.5];
    let best=Infinity;
    for(let i=0;i<3;i++){
        const a=points[(i+1)%3],b=points[(i+2)%3],d=sub(b,a);
        const t=Math.max(0,Math.min(1,dot(sub(click,a).concat(0),d.concat(0))/(d[0]*d[0]+d[1]*d[1]||1)));
        const distance=Math.hypot(...sub(click,add(a,scale(d,t))));
        if(distance<best){best=distance;pickedEdge=i;}
    }
}
function selectionDescription(m){
    const level=$('level').value;
    if(level==='edge'){
        const points=trianglePoints(),a=points[(pickedEdge+1)%3],b=points[(pickedEdge+2)%3];
        $('info').textContent+=' · 边 '+(pickedEdge+1)+' · '+Math.hypot(...sub(a,b)).toFixed(3)+' mm';
    }else if(level==='resource'||level==='root'||level==='mesh'){
        const name=level==='root'?scene.names[m.group]:level==='resource'?m.resource:m.name;
        $('info').textContent=$('level').selectedOptions[0].text+' · '+name+' · '+scene.meshes.filter(selectionFilter(m)).length+' 个几何体';
    }
    if(m.kind)$('info').textContent+=' · '+m.kind;
    if(m.excluded)$('info').textContent+=' · PS 工具定义免检';
    $('select').title=['edge','face'].includes(level)?'在 PS 选中所属几何体':'按所选层级反选';
}
$('level').onchange=()=>{if(frame){selected=-1;draw();describe();}};
$('robotList').onchange=()=>{if($('reach').checked)$('reach').onchange();};

function workbenchMessage(data){
    if(data.type!=='settings')return false;
    for(const id of optionIds){
        const el=$(id),v=data.options?.[id];
        if(!el || v==null)continue;
        if(el.type==='checkbox')el.checked=v===true;
        else if(el.tagName!=='SELECT'||[...el.options].some(o=>o.value===v))el.value=v;
        if(el.closest('#lighting') && el.type==='range')el.oninput?.();
    }
    return true;
}
function savePreferences(){
    if(producing || playing || changingScope)return;
    const options={};
    for(const id of optionIds)if($(id))options[id]=$(id).type==='checkbox'?$(id).checked:$(id).value;
    const model=frame?{camera:{center,radius,zoom,yaw,pitch,psBasis},robot:$('robotList').value,
        hidden:scene.meshes.flatMap((m,i)=>m.hidden?[i]:[]),sets:[...localSets],scope:appliedKey}:undefined;
    send('prefs:'+JSON.stringify({options,revision:scene?.revision,model}));
}
function configureScene(data){
    for(const i of data.saved?.hidden||[])if(data.meshes[i])data.meshes[i].hidden=true;
    const robots=data.robots||[];
    $('robotList').replaceChildren(...robots.map(r=>new Option(r.name,r.id)));
    $('robotList').hidden=!robots.length;
    if(robots.some(r=>r.id===data.saved?.robot))$('robotList').value=data.saved.robot;
    if(data.saved?.sets)for(const [key,set] of data.saved.sets){
        localSets.set(key,set);localSequence=Math.max(localSequence,Number(key.slice(6))||0);
    }
}
function restoreScene(){
    const saved=scene.saved;
    const excluded=scene.meshes.filter(m=>m.excluded).length;
    $('stats').textContent+='\n机器人 '+(scene.robots?.length||0)+' · 免检实体 '+excluded+
        (scene.toolErrors?' · '+scene.toolErrors+' 把工具免检定义读取失败':'');
    if(saved?.camera && saved.camera.radius>0 && saved.camera.zoom>0){
        ({center,radius,zoom,yaw,pitch,psBasis}=saved.camera);
        draw();
    }
    if(saved && saved.scope!=='all'){
        updateSetList(saved.scope);
        const filter=setDetails();
        applySet({...($('applySet').disabled?{key:'all'}:filter),hidden:saved.hidden||[]});
    }else savePreferences();
    $('photo').disabled=scene.meshes.every(m=>m.hidden);
    renderTree();
}
document.addEventListener('change',e=>{
    if(optionIds.includes(e.target.id)||e.target.id==='robotList')savePreferences();
});
canvas.addEventListener('pointerup',()=>savePreferences());
let saveDelay;
canvas.addEventListener('wheel',()=>{clearTimeout(saveDelay);saveDelay=setTimeout(savePreferences,240);});
for(const id of ['fit','deleteSet'])$(id).addEventListener('click',()=>setTimeout(savePreferences,0));
