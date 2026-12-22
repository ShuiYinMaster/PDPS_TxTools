// Visibility belongs to the viewport. Contact scopes operate on the complete loaded scene.
let roots=[], leafRows=new Map(), selectedRow=null, draft=null, nativeSets=[];
let modelRevision=0, studyGeneration, localSequence=0, appliedKey='', changingScope=false;
const localSets=new Map();
const browseOnly=()=>frame.checkable===false || (frame.checkable==null && scene.names.length<2 && (!frame.scopeKey || frame.scopeKey==='all'));
function panel(mode){
    $('browser').hidden=!mode;
    $('treeToggle').classList.toggle('active',mode==='tree');
    $('setsToggle').classList.toggle('active',mode==='sets');
    $('panelTitle').textContent=mode==='sets'?'干涉集':'模型结构';
    $('setPane').hidden=mode!=='sets'||!!draft;
    $('editSet').hidden=mode!=='sets'||!draft;
    renderTree();
}
$('treeToggle').onclick=()=>panel($('treeToggle').classList.contains('active')?'':'tree');
$('setsToggle').onclick=()=>panel($('setsToggle').classList.contains('active')?'':'sets');
$('closeTree').onclick=()=>panel('');
function resetTree(){
    roots=[]; leafRows.clear(); selectedRow=null;
    draft=null; nativeSets=[]; appliedKey=''; changingScope=false;
    $('treeSearch').value='';
    $('tree').replaceChildren();
    $('visibleCount').textContent='';
    $('currentSet').textContent='尚未载入模型';
    $('editSet').hidden=true;
    $('setPane').hidden=!$('setsToggle').classList.contains('active');
    updateSetList('all');
}
function buildTree(){
    modelRevision=scene.revision;
    if(studyGeneration!==scene.generation) localSets.clear();
    studyGeneration=scene.generation;
    const branches=(scene.tree||[]).map(item=>({...item,children:[],indices:[],open:item.parent<0}));
    roots=[];
    branches.forEach(node=>{
        if(node.parent<0)roots.push(node);
        else branches[node.parent].children.push(node);
    });
    scene.meshes.forEach((m,i)=>{
        const leaf={name:m.name,id:m.id,mesh:m,indices:[i]};
        const parent=branches[m.parent];
        if(!parent){roots.push(leaf);return;}
        parent.children.push(leaf);
        for(let p=parent;p;p=branches[p.parent])p.indices.push(i);
    });
    updateSetList('all');
    renderTree();
}
function markTreeSelection(mesh){
    const row=leafRows.get(mesh);
    if(selectedRow===row)return;
    selectedRow?.classList.remove('selected');
    selectedRow=row;
    row?.classList.add('selected');
}
function visibility(indices,visible,solo=false){
    if(!frame)return;
    const hidden=new Set(scene.meshes.flatMap((m,i)=>solo||m.hidden?[i]:[]));
    for(const i of indices)if(visible)hidden.delete(i);else hidden.add(i);
    applySet({hidden:[...hidden],fit:solo&&visible});
}
$('reveal').onclick=()=>visibility(scene?.meshes.map((_,i)=>i)||[],true);
$('hideAll').onclick=()=>visibility([],false,true);
$('treeSearch').oninput=()=>renderTree();
$('collapseTree').onclick=()=>{
    function close(node){node.open=false;node.children?.forEach(close);}
    roots.forEach(close); $('treeSearch').value=''; renderTree();
};
function renderTree(){
    if($('browser').hidden)return;
    const tree=$('tree'), scroll=tree.scrollTop;
    tree.replaceChildren();leafRows.clear();selectedRow=null;
    if(!roots.length)return;
    const search=$('treeSearch').value.trim().toLowerCase();
    const editing=draft && !$('editSet').hidden;
    const fragment=document.createDocumentFragment();
    function match(node){
        node.match=!search || (node.name+' '+node.id+' '+(node.kind||'')).toLowerCase().includes(search);
        node.found=node.match;
        if(search && node.children)for(const child of node.children)node.found=match(child)||node.found;
        return node.found;
    }
    function addNode(node,depth,parentMatch){
        if(search && !parentMatch && !node.found)return;
        const row=document.createElement('div');
        row.className='node';
        row.style.paddingLeft=(6+depth*13)+'px';
        const button=(text,title,fn)=>{
            const el=document.createElement('button');
            el.textContent=text;el.title=title;el.onclick=fn;row.append(el);return el;
        };
        const toggle=()=>{node.open=!node.open;renderTree();};
        const open=node.open||!!search;
        const arrow=button(node.children?(open?'▾':'▸'):'',open?'折叠':'展开',toggle);
        arrow.className='toggle';arrow.disabled=!node.children||!!search;
        const box=document.createElement('input');
        box.type='checkbox';box.setAttribute('aria-label','显示 '+node.name);
        const n=node.indices.reduce((sum,i)=>sum+(!scene.meshes[i].hidden?1:0),0);
        box.checked=n===node.indices.length;box.indeterminate=n>0&&!box.checked;
        box.onchange=()=>visibility(node.indices,box.checked);
        row.append(box);
        const name=document.createElement('span');
        name.className='name'+(n?'':' dim');
        name.textContent=(node.kind?'['+node.kind+'] ':'')+(node.name||node.id)+(node.mesh?.excluded?' · 免检':'');
        name.title=name.textContent+' · PS ID '+node.id+' · '+node.indices.length+' 个几何体';
        name.onclick=node.children&&!search?toggle:()=>box.click();
        row.append(name);
        if(editing){
            for(const side of ['A','B']){
                const count=node.indices.reduce((sum,i)=>sum+(draft.sides[i]===side?1:0),0);
                const full=count===node.indices.length;
                const action=button(side,(full?'移出':'加入')+side+' 侧',()=>{
                    for(const i of node.indices)draft.sides[i]=full?'':side;
                    renderTree();
                });
                action.className=full?'side'+side:count?'partial':'';
                action.setAttribute('aria-pressed',full?'true':count?'mixed':'false');
            }
        }else {
            if(node.mesh?.side){
                const side=document.createElement('span');
                side.textContent=['','A','B','A/B'][node.mesh.side];
                side.className=node.mesh.side===2?'sideB':'sideA';
                side.title='当前干涉集成员';
                row.append(side);
            }
            button('只显','仅显示此分支并适配',()=>visibility(node.indices,true,true));
        }
        if(node.mesh)leafRows.set(node.mesh,row);
        fragment.append(row);
        if(open && node.children)for(const child of node.children)addNode(child,depth+1,parentMatch||node.match);
    }
    for(const root of roots)if(match(root))addNode(root,0,false);
    tree.append(fragment);
    if(!tree.childElementCount)tree.textContent='没有匹配的对象';
    tree.scrollTop=scroll;
    $('visibleCount').textContent=scene.meshes.filter(m=>!m.hidden).length+' / '+scene.meshes.length;
    markTreeSelection(scene.meshes.find(m=>selected>=m.first && selected<m.first+m.count));
    if(editing)updateDraft();
}

function setDetails(){
    const key=$('setList').value, local=localSets.get(key);
    const ps=nativeSets.find(s=>'ps:'+s.id===key);
    let a=[],b=[],missing=0,info='按输入项检查，复合输入自动按所属子资源分组。';
    if(ps){
        ({a,b,missing}=ps);
        info='A · '+ps.first.join('、')+'\nB · '+ps.second.join('、');
        if(ps.nearMiss!=null || ps.penetration!=null)
            info+='\nPS 参考值 · 近失 '+(ps.nearMiss==null?'默认':ps.nearMiss+' mm')+' · 允许穿透 '+(ps.penetration==null?'默认':ps.penetration+' mm');
    }else if(local){
        const indices=new Map((scene?.meshes||[]).map((m,i)=>[m.key,i]));
        const resolve=keys=>keys.map(k=>indices.get(k)).filter(i=>i!==undefined);
        a=resolve(local.a);b=resolve(local.b);
        missing=local.a.length+local.b.length-a.length-b.length;
        info='随上次模型设置保存在本机。';
    }
    if(ps||local)info+='\n已匹配几何体 A '+a.length+' / B '+b.length+(missing?' · 未匹配 '+missing+' 项':'');
    $('setInfo').textContent=info;
    $('applySet').textContent=missing?'仅应用已载入':'应用';
    $('applySet').disabled=!frame || changingScope || (key!=='all' && (!a.length||!b.length||new Set([...a,...b]).size<2));
    $('loadSet').hidden=!ps;
    $('loadSet').disabled=!!scene&&!frame;
    $('newSet').disabled=!frame;
    $('deleteSet').hidden=$('editLocal').hidden=!local;
    $('editLocal').disabled=!frame;
    return {key,name:local?.name,a,b};
}
function updateSetList(prefer){
    const select=$('setList');
    select.replaceChildren(new Option('全部资源之间','all'));
    for(const ps of nativeSets)select.add(new Option('PS · '+ps.name+(ps.active?'':'（未启用）'),'ps:'+ps.id));
    for(const [key,s] of localSets)select.add(new Option('自定义 · '+s.name,key));
    select.value=prefer||'all';
    if(select.selectedIndex<0)select.value='all';
    setDetails();
}
function applySet(settings){
    send('scope:'+JSON.stringify({revision:modelRevision,...settings}));
}
$('setList').onchange=setDetails;
$('refreshSets').onclick=()=>send('sets');
$('applySet').onclick=()=>applySet(setDetails());
$('loadSet').onclick=()=>applySet({key:$('setList').value,load:true});
function startEdit(key){
    const original=localSets.get(key);
    const a=new Set(original?.a),b=new Set(original?.b);
    draft={key,sides:scene.meshes.map(m=>a.has(m.key)?'A':b.has(m.key)?'B':'')};
    $('setName').value=original?.name||'';
    $('treeSearch').value='';
    panel('sets');$('setName').focus();
}
function updateDraft(){
    const a=draft.sides.filter(s=>s==='A').length,b=draft.sides.filter(s=>s==='B').length;
    $('draftCount').textContent='点击树中 A / B 分配几何体。A '+a+' · B '+b;
    $('saveSet').disabled=!a || !b || !$('setName').value.trim();
}
$('setName').oninput=updateDraft;
$('newSet').onclick=()=>startEdit('local:'+(++localSequence));
$('editLocal').onclick=()=>startEdit($('setList').value);
$('cancelEdit').onclick=()=>{draft=null;panel('sets');};
$('clearSides').onclick=()=>{draft.sides.fill('');renderTree();};
$('saveSet').onclick=()=>{
    const name=$('setName').value.trim(),key=draft.key;
    if([...localSets].some(([k,v])=>k!==key&&v.name===name)){
        $('draftCount').textContent='已有同名自定义集，请修改名称。';return;
    }
    const keys=side=>scene.meshes.filter((m,i)=>draft.sides[i]===side).map(m=>m.key);
    localSets.set(key,{name,a:keys('A'),b:keys('B')});
    draft=null;panel('sets');updateSetList(key);applySet(setDetails());
};
$('deleteSet').onclick=()=>{
    const key=$('setList').value;
    if(localSets.delete(key) && appliedKey===key)applySet({key:'all'});
    updateSetList('all');
};
function setFrameScope(first){
    const key=frame.scopeKey||'all';
    if(!first && !changingScope && appliedKey===key)return;
    changingScope=false;appliedKey=key;
    const sides=frame.scopeMask ? atob(frame.scopeMask) : null;
    scene.meshes.forEach((m,i)=>m.side=sides?sides.charCodeAt(i):null);
    $('gap').disabled=browseOnly();
    $('currentSet').textContent='当前检查 · '+(frame.scopeLabel||'全部资源之间');
    updateSetList(key);
    if(!first)$('notice').textContent=scene.meshes.every(m=>m.hidden)?'已隐藏全部模型，点击「全显」恢复检查。':
        '已更新检查范围 · '+frame.scopeLabel;
    renderTree();
    if(!first)savePreferences();
}
function treeMessage(data){
    if(data.type==='reset' && data.revision!=null)modelRevision=data.revision;
    if(data.type==='sets'){
        modelRevision=data.revision;nativeSets=data.sets;
        updateSetList($('setList').value||appliedKey);
        if(data.error)$('notice').textContent=data.error;
        else if(!nativeSets.length)$('setInfo').textContent+='\n当前工程没有 PS 原生干涉集。';
        return true;
    }
    if(data.type==='scopeError'){
        $('notice').textContent=data.text;
        renderTree();return true;
    }
    if(data.type!=='scopePending')return false;
    const hidden=new Set(data.hidden);
    scene.meshes.forEach((m,i)=>m.hidden=hidden.has(i));
    if(scene.meshes.some(m=>m.hidden && selected>=m.first && selected<m.first+m.count))selected=-1;
    frame.hits=[];frame.pairs=[];
    $('photo').disabled=hidden.size===scene.meshes.length;
    $('zoomPair').disabled=$('isolate').disabled=true;
    $('legend').textContent='重新计算中…';
    updatePairs();
    changingScope=true;
    pendingFocus=null;focusIndex=-1;isolated=false;
    $('isolate').textContent='仅看相交面';
    $('pairs').value='-1';
    $('gap').disabled=true;
    $('notice').textContent='正在计算 · '+data.label;
    clearGap();setDetails();renderTree();
    if(data.fit)fit();
    return true;
}
