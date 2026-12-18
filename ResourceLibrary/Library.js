'use strict';
const paths={
focus:'M3 9V3H9M15 3H21V9M21 15V21H15M9 21H3V15M8 8H16V16H8Z',
left:'M15 5L8 12 15 19',right:'M9 5L16 12 9 19',
cube:'M12 2L22 7.5V17L12 22.5 2 17V7.5Z M2 7.5L12 13 22 7.5 M12 13V22 M7 5L17 10',
star:'M12 2L15 8.5 22.3 9.4 17 14.6 18.4 22 12 18.4 5.6 22 7 14.6 1.7 9.4 9 8.5Z',
time:'M4 5A10 10 0 1 1 2 13M4 1V6H9M12 6V12L16 14',
folder:'M2 19V5Q2 4 3 4H9L12 7H21Q22 7 22 8V19Q22 20 21 20H3Q2 20 2 19Z',
layers:'M2 7L12 2 22 7 12 12Z M2 12L12 17 22 12 M2 17L12 22 22 17',
database:'M3 6A9 4 0 1 0 21 6A9 4 0 1 0 3 6M3 6V18C3 23 21 23 21 18V6M3 12C3 17 21 17 21 12',
search:'M17 10A7.5 7.5 0 1 0 2 10A7.5 7.5 0 1 0 17 10M15 15.5L22 22',
plus:'M4 12H20M12 4V20',refresh:'M21 10A9.2 9.2 0 0 0 4 7L2 10M2 4V10H8M3 14A9.2 9.2 0 0 0 20 17L22 14M16 14H22V20',
tray:'M2 14L5 5H19L22 14V20H2ZM2 14H8L10 16H14L16 14H22',
filter:'M2 6H6M11 6H22M2 17H13M18 17H22M11 6A2.5 2.5 0 1 1 6 6A2.5 2.5 0 1 1 11 6M18 17A2.5 2.5 0 1 1 13 17A2.5 2.5 0 1 1 18 17',
grid:'M3 3H10V10H3ZM14 3H21V10H14ZM3 14H10V21H3ZM14 14H21V21H14Z',
list:'M3 5H5M9 5H21M3 12H5M9 12H21M3 19H5M9 19H21',
full:'M3 9V3H9M15 3H21V9M21 15V21H15M9 21H3V15',
rotate:'M21 12C21 18 3 21 3 14C3 9 12 7 17 9L15 5M17 9L13 12M9 16C5 5 12 0 16 5M18 12C19 21 12 24 10 19',
pan:'M12 2V22M2 12H22M9 5L12 2 15 5M9 19L12 22 15 19M5 9L2 12 5 15M19 9L22 12 19 15',
check:'M4 12L10 18 20 6',compare:'M3 4H9V20H3ZM15 4H21V20H15ZM12 2V22',
monitor:'M2 4H22V17H2ZM8 21H16M12 17V21',
close:'M5 5L19 19M19 5L5 19',max:'M4 4H20V20H4Z',minus:'M3 12H21',
add:'M3 11V4H21V20H3V11M7 12H17M12 7V17',
};
const $=id=>document.getElementById(id);
const byModel=new Intl.Collator('zh-CN',{numeric:true});
const names={supplier:'菲斯特焊钳',personal:'个人资源库',shared:'公司共享库',project:'当前项目库'};
const params={Type:'钳型',Transformer:'变压器',Depth:'喉深',Width:'喉宽',Force:'加压力',Stroke:'工作行程',Motor:'马达位置',Flange:'法兰位置',Arm:'电极臂',Offset:'偏心',TransformerPosition:'变压器位置',Format:'原始格式'};
const units={Depth:'mm',Width:'mm',Force:'N',Stroke:'mm',Offset:'mm'};
const settings={Flange:'flange',Transformer:'transformer',Folder:'folder'};
const deviceNames=new Map(Object.entries({
    robot:'机器人',robotcontroller:'机器人控制器',controller:'控制器',plcresource:'PLC 资源',
    gun:'焊钳',weldgun:'焊钳',weldinggun:'焊钳',spotweldgun:'点焊钳',gripper:'抓手',
    fixture:'夹具',turntable:'转台',conveyor:'输送机',positioner:'变位机',fence:'围栏',
    device:'设备',tool:'通用工具',equipment:'装备',part:'零件'
}));
function deviceName(type){
    const key=type.toLowerCase().replace(/^pm(?=.+prototype$)/,'').replace(/prototype$/,'').replace(/[_ -]/g,'');
    return deviceNames.get(key)||type;
}
function indexDevices(r,types){
    if(r.Format!=='COJT')return;
    const records=r.Prototypes||[];
    const names=new Set();
    for(const p of records){
        const name=deviceName(p.Type);
        names.add(name);
        if(!types.has(name))types.set(name,new Set());
        types.get(name).add(p.Type);
    }
    if(!names.size){
        names.add('未分类');
        if(!types.has('未分类'))types.set('未分类',new Set());
    }
    // Show specific types before a generic tool declaration from another project.
    r.devices=[...names].sort((a,b)=>Number(a==='通用工具')-Number(b==='通用工具'));
    r.definitions=records.map(p=>[p.Type,p.Family].filter(Boolean).join(' / ')).join('、');
}
const host=window.chrome.webview;
const send=(action,data={})=>host.postMessage({action,...data});
const node=(tag,text,cls)=>{
    const el=document.createElement(tag);
    if(text!=null) el.textContent=text;
    if(cls) el.className=cls;
    return el;
};
function icon(name){
    const el=node('i');
    // Only static path constants belong in this markup.
    el.innerHTML='<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.75" stroke-linejoin="round" stroke-linecap="round"><path d="'+paths[name]+'"/></svg>';
    return el;
}
function button(label,action,cls){
    const el=node('button',label,cls);
    el.onclick=action;
    return el;
}
function label(id,text){$(id).textContent=text;}
function active(id,on){$(id).classList.toggle('active',on);}
document.querySelectorAll('[data-icon]').forEach(i=>i.replaceWith(icon(i.dataset.icon)));
let isFst=false, vendors=[], kind, roots, root, project, items=[], selected, scope='', viewer, preview, mode, timer;
let stars, historyKeys, comparison, queue, restoreSelection=false;
const lastKind=localStorage.getItem('lastLibrary');
const scopes=['favorites','recent','queueScope'];
const key=r=>r.identity;
const storeKey=(name,k=kind,path=root)=>'v1:'+k+':'+(path||'').toLowerCase()+':'+name;
function read(name,k,path){
    try{return new Set(JSON.parse(localStorage.getItem(storeKey(name,k,path))||'[]'));}
    catch{return new Set();}
}
const save=(name,values)=>localStorage.setItem(storeKey(name),JSON.stringify([...values]));
let indexed=new Map(), incoming;
const filteredSet=set=>[...set].map(k=>indexed.get(k)).filter(Boolean);
function notice(text){
    if($('popup').open){label('dialogNotice',text);return;}
    clearTimeout(timer);
    $('toast').hidden=false;
    label('toast',text);
    $('toast').title=text;
    timer=setTimeout(()=>$('toast').hidden=true,6500);
}
function resetFilters(){
    $('filters').reset();
    $('format').value='';
    $('search').value='';
    $('sort').value='Model';
    scope='';
}
for(const field of ['Depth','Width','Force','Stroke']){
    const row=node('div',null,'range'), group=node('div');
    row.append(node('span',units[field]),params[field],group);
    for(const bound of ['Min','Max']){
        const input=node('input');
        input.id=field+bound;
        input.type='number';
        input.step='any';
        input.placeholder=bound==='Min'?'最小值':'最大值';
        input.setAttribute('aria-label',params[field]+input.placeholder);
        if(bound==='Max') group.append('–');
        group.append(input);
    }
    $('ranges').append(row);
}
const deviceFilters=new Map();
function clearDevices(){
    for(const {input} of deviceFilters.values())input.checked=false;
}
$('clearDevices').onclick=()=>{clearDevices();draw(true);};
function fillDevices(types){
    const names=[...types.keys()].sort((a,b)=>Number(a==='未分类')-Number(b==='未分类')||byModel.compare(a,b));
    for(const name of names){
        const row=node('label'),input=node('input'),count=node('small');
        input.type='checkbox';
        row.title=[name,...types.get(name)].join(' · ');
        row.append(input,node('span',name,'ell'),count);
        $('deviceTypes').append(row);
        deviceFilters.set(name,{input,count});
    }
}
function clearChoices(){
    deviceFilters.clear();
    $('deviceTypes').replaceChildren();
    $('formats').replaceChildren();
}
function fillFilters(types){
    clearChoices();
    for(const [field,id] of Object.entries(settings)){
        const choices=new Set(),options=document.createDocumentFragment();
        if(isFst?field!=='Folder':field==='Folder'){
            for(const r of items)if(r[field])choices.add(r[field]);
        }
        options.append(new Option('全部',''));
        for(const v of [...choices].sort())options.append(new Option(v,v));
        $(id).replaceChildren(options);
    }
    if(isFst)return;
    fillDevices(types);
    const formats=new Map();
    for(const r of items) formats.set(r.Format,(formats.get(r.Format)||0)+1);
    for(const [format,count] of [['',items.length],...[...formats].sort((a,b)=>b[1]-a[1])]){
        const b=button('',()=>{
            if(format!=='COJT')clearDevices();
            $('format').value=format;
            draw(true);
        });
        b.type='button';
        b.dataset.format=format;
        b.append(icon(format?'cube':'layers'),format||'全部格式',node('span',number(count)));
        $('formats').append(b);
    }
}
function filterItems(){
    const fields=Object.entries(settings).map(([field,id])=>[field,$(id).value]).filter(([,v])=>v);
    const format=$('format').value;
    $('devices').hidden=!deviceFilters.size||!!format&&format!=='COJT';
    const chosen=new Set(),counts=new Map();
    for(const [name,{input}] of deviceFilters)if(input.checked)chosen.add(name);
    $('clearDevices').disabled=!chosen.size;
    for(const b of $('formats').children){
        b.classList.toggle('active',b.dataset.format===format);
        b.setAttribute('aria-pressed',b.dataset.format===format);
    }
    const search=$('search').value.trim().toLowerCase().split(/\s+/);
    const type=$('filters').elements.type.value;
    const limits=['Depth','Width','Force','Stroke'].map(f=>[f,$(f+'Min').valueAsNumber,$(f+'Max').valueAsNumber]);
    const matches=items.filter(r=>{
        if(format&&r.Format!==format)return false;
        if(scope==='favorites'&&!stars.has(key(r)) || scope==='recent'&&!historyKeys.has(key(r))) return false;
        if(scope==='queueScope'&&!queue.has(key(r)))return false;
        if(isFst && type && r.Type!==type) return false;
        for(const [field,val] of fields){
            if(r[field]!==val) return false;
        }
        if(isFst && limits.some(([f,min,max])=>
            (!isNaN(min)&&(r[f]==null||r[f]<min))||(!isNaN(max)&&(r[f]==null||r[f]>max)))) return false;
        if(!search.every(word=>r.search.includes(word)))return false;
        // Count distinct packages within the search, directory and favorites scope, before type selection.
        if(r.devices)for(const name of r.devices)counts.set(name,(counts.get(name)||0)+1);
        return !chosen.size||r.devices?.some(name=>chosen.has(name));
    });
    for(const [name,{input,count}] of deviceFilters){
        const n=counts.get(name)||0;
        input.disabled=!n&&!input.checked;
        count.textContent=number(n);
    }
    const sort=$('sort').value;
    if(scope==='recent'){
        const rank=new Map([...historyKeys].map((id,i)=>[id,i]));
        matches.sort((a,b)=>rank.get(key(b))-rank.get(key(a)));
    }else if(sort!=='Model') matches.sort((a,b)=>a[sort]==null?1:b[sort]==null?-1:(a[sort]-b[sort])*(sort==='Force'?-1:1));
    return matches;
}
function value(r,f){
    const v=r[f];
    return v==null||v===''?'—':v+(f==='Type'?' 型':units[f]?' '+units[f]:'');
}
function thumb(r){
    if(!r.HasPicture) return icon('cube');
    const im=node('img');
    im.alt=r.Model;
    im.loading='lazy';
    im.onerror=()=>im.replaceWith(icon('cube'));
    if(r.Kind==='supplier') im.onload=()=>supplierThumbnail(im);
    im.src='picture/'+r.Id;
    return im;
}
// The FST catalog uses a solid blue CAD background. Keep the original image
// for the detail tab and use a transparent canvas only in the card grid.
function supplierThumbnail(im){
    if(!im.isConnected || !im.closest('.thumb') || im.naturalWidth*im.naturalHeight>4000000) return;
    const canvas=node('canvas');
    canvas.width=im.naturalWidth;canvas.height=im.naturalHeight;
    canvas.setAttribute('aria-label',im.alt);
    const ctx=canvas.getContext('2d');
    ctx.drawImage(im,0,0);
    const pixels=ctx.getImageData(0,0,canvas.width,canvas.height), d=pixels.data;
    const [r,g,b]=d.subarray(0,3);
    const bg=i=>d[i]===r && d[i+1]===g && d[i+2]===b;
    if(b-r<45 || g<=r || b<=g || !bg(4*canvas.width-4) || !bg(d.length-4) || !bg(d.length-4*canvas.width)) return;
    for(let i=0;i<d.length;i+=4) if(bg(i))d[i+3]=0;
    ctx.putImageData(pixels,0,0);
    im.replaceWith(canvas);
}
function starButton(r,b){
    b.replaceChildren(icon('star'));
    const marked=stars.has(key(r));
    b.title=marked?'取消收藏':'加入收藏';
    b.classList.toggle('starred',marked);
    b.onclick=e=>{
        e.stopPropagation();
        if(marked) stars.delete(key(r));else stars.add(key(r));
        save('stars',stars);
        if(scope==='favorites')draw();
        else {
            starButton(r,b);
            if(r===selected)starButton(r,$('favorite'));
            for(const [i,el] of mounted)if(results[i]===r)starButton(r,el.querySelector('.star'));
        }
    };
}
function folderLabel(folder){
    if(!folder) return '根目录';
    const parts=folder.split('\\');
    return parts.length>3 ? parts[0]+'  /  …  /  '+parts.slice(-2).join('  /  ') : parts.join('  /  ');
}
function card(r,index){
    const el=node('div',null,'card');
    el.title=[displayName(r),r.definitions||r.ClassificationIssue,r.Folder].filter(Boolean).join('\n');
    el.dataset.id=r.Id;
    el.id='item-'+r.Id;
    el.setAttribute('role','option');
    el.setAttribute('aria-setsize',results.length);
    el.setAttribute('aria-posinset',index+1);
    const pic=node('div',null,'thumb'), fav=node('button',null,'star'), line=node('small');
    pic.append(thumb(r));
    fav.tabIndex=-1;
    starButton(r,fav);
    const tag=node('span',r.Type?value(r,'Type'):r.Format,'tag');
    tag.dataset.format=r.Format;
    if(!r.HasModel) line.append(r.VersionId?'版本文件不可用':'未匹配到 STEP');
    else if(isFst) line.append(node('span',(r.Depth??'—')+' × '+value(r,'Width')),node('span',value(r,'Force')));
    else {
        const path=node('span',folderLabel(r.Folder),'ell path');
        if(r.devices){
            const brief=r.devices.length>1&&!cards.classList.contains('list');
            const name=r.devices.find(d=>deviceFilters.get(d).input.checked)||r.devices[0];
            line.append(node('span',brief?name+' +'+(r.devices.length-1):r.devices.join(' / '),'device ell'));
        }
        line.append(icon('folder'),path);
        if(!r.CanImport)line.append(node('span','仅预览','badge'));
    }
    const quick=button('',e=>{
        e.stopPropagation();
        cards.focus({preventScroll:true});
        toggleQueue(r);
    },'quick');
    quick.tabIndex=-1;
    el.append(tag,pic,node('strong',displayName(r)),line,quick,fav);
    markQueue(r,quick);
    el.oncontextmenu=e=>resourceMenu(e,r);
    el.onclick=()=>{
        cards.focus({preventScroll:true});
        select(r,true);
    };
    return el;
}

// Keep only a few rows beyond the viewport. Preserve existing nodes and image
// requests while their resources are visible, including while dragging the scrollbar.
const cards=$('cards'), track=node('div',null,'track'), mounted=new Map();
let results=[], columns=1, pitch=1, gap=10, selectedIndex=-1, scrollFrame, scrollScale=1;
const logicalTop=()=>Math.round(cards.scrollTop*scrollScale);
const number=n=>n.toLocaleString('zh-CN');
function mark(el,r){
    el.classList.toggle('chosen',r===selected);
    el.setAttribute('aria-selected',r===selected);
}
function renderWindow(){
    if(!results.length||!track.isConnected) return;
    const top=logicalTop(),shift=top-cards.scrollTop;
    const first=Math.floor(top/pitch)*columns;
    const end=Math.min(results.length,Math.ceil((top+cards.clientHeight)/pitch)*columns);
    const start=Math.max(0,first-2*columns), stop=Math.min(results.length,end+2*columns);
    for(const [i,el] of mounted){
        if(i<start||i>=stop){el.remove();mounted.delete(i);}
    }
    for(let i=start;i<stop;i++){
        const y=(Math.floor(i/columns)*pitch+2-shift)+'px';
        if(mounted.has(i)){
            if(scrollScale!==1)mounted.get(i).style.top=y;
            continue;
        }
        const r=results[i], el=card(r,i);
        el.style.top=y;
        const col=i%columns;
        el.style.left='calc('+100*col/columns+'% + '+(gap*col/columns)+'px)';
        el.style.width='calc('+100/columns+'% - '+gap*(columns-1)/columns+'px)';
        el.style.height=(pitch-gap)+'px';
        mark(el,r);
        track.append(el);
        mounted.set(i,el);
    }
    label('range',number(first+1)+' – '+number(end)+' / '+number(results.length));
}
function layout(anchor){
    if(!results.length) return;
    mounted.clear();
    track.replaceChildren();
    const list=cards.classList.contains('list');
    gap=list?7:12;
    columns=list?1:Math.max(1,Math.min(5,Math.floor((cards.clientWidth+gap)/205)));
    const width=(cards.clientWidth-gap*(columns-1))/columns;
    pitch=gap+(list?78:Math.round(Math.max(177,Math.min(258,width*.55+79))));
    // Keep the scrollbar within browser layout limits. Map its endpoints to
    // the entire logical list without shrinking cards or dropping the last rows.
    const height=Math.ceil(results.length/columns)*pitch-gap+4;
    const physical=Math.min(height,8000000), viewport=cards.clientHeight;
    scrollScale=height>physical?(height-viewport)/(physical-viewport):1;
    track.style.height=physical+'px';
    track.style.overflow=scrollScale>1?'clip':'';
    if(anchor!=null) cards.scrollTop=Math.floor(anchor/columns)*pitch/scrollScale;
    renderWindow();
}
new ResizeObserver(()=>{
    if(!results.length) return;
    const first=Math.floor(logicalTop()/pitch)*columns;
    layout(first);
}).observe(cards);
cards.onscroll=()=>{
    if(!scrollFrame)scrollFrame=requestAnimationFrame(()=>{scrollFrame=null;renderWindow();});
};
function displayList(list){
    const first=Math.floor(logicalTop()/pitch)*columns;
    const last=Math.ceil((logicalTop()+cards.clientHeight)/pitch)*columns;
    cards.classList.toggle('list',list);
    active('mode',list);active('gridMode',!list);
    $('mode').setAttribute('aria-pressed',list);
    $('gridMode').setAttribute('aria-pressed',!list);
    layout(selectedIndex>=first&&selectedIndex<last?selectedIndex:first);
}
function draw(reset=false){
    results=filterItems();
    if(reset)cards.scrollTop=0;
    label('total',number(results.length)+' 个资源');
    label('title',scope==='favorites'?'我的收藏':scope==='recent'?'最近使用':scope==='queueScope'?'待导入清单':names[kind]);
    for(const id of ['favorites','recent','queueScope']) active(id,scope===id);
    $('sort').disabled=scope==='recent';
    if(!results.length){
        mounted.clear();track.replaceChildren();label('range','');
        cards.replaceChildren(node('div',scope==='queueScope'&&!filteredSet(queue).length?'清单为空，点击资源旁的 ＋ 添加':'没有匹配的资源','empty'));
    }else{
        if(!track.isConnected)cards.replaceChildren(track);
        layout();
    }
    select(!reset&&results.includes(selected)?selected:results[0],false);
    updateSets();
}
function reveal(index){
    const y=Math.floor(index/columns)*pitch,top=logicalTop();
    if(y<top) cards.scrollTop=Math.floor(y/scrollScale);
    else if(y+pitch-gap+4>top+cards.clientHeight)
        cards.scrollTop=Math.ceil((y+pitch-gap+4-cards.clientHeight)/scrollScale);
    renderWindow();
}
function go(index){
    if(!results.length)return;
    index=Math.max(0,Math.min(results.length-1,index));
    reveal(index);
    select(results[index],true);
}
cards.onkeydown=e=>{
    if(e.code==='Space'){
        e.preventDefault();
        if(!e.repeat)toggleQueue(selected);
        return;
    }
    const jump=columns*Math.max(1,Math.floor(cards.clientHeight/pitch));
    const delta={ArrowDown:columns,ArrowUp:-columns,ArrowLeft:-1,ArrowRight:1,
        PageUp:-jump,PageDown:jump,Home:-results.length,End:results.length};
    if(!(e.key in delta))return;
    e.preventDefault();go(selectedIndex+delta[e.key]);
};
$('previous').onclick=()=>go(selectedIndex-1);
$('nextItem').onclick=()=>go(selectedIndex+1);
$('locate').onclick=()=>{reveal(selectedIndex);cards.focus({preventScroll:true});};
let lastWheel=0;
function stepWheel(e){
    if(!e.shiftKey||!results.length) return;
    e.preventDefault();
    const delta=e.deltaY||e.deltaX;
    if(delta&&performance.now()-lastWheel>90){
        go(selectedIndex+Math.sign(delta));lastWheel=performance.now();
    }
}
for(const el of [cards,$('viewport')])el.addEventListener('wheel',stepWheel,{passive:false});
function markQueue(r,b){
    const on=!!r&&queue.has(key(r));
    b.disabled=!on&&!r?.CanImport;
    b.title=b.disabled?'请选择可导入的资源':on?'已加入清单，点击移出':'加入待导入清单';
    b.setAttribute('aria-label',b.title+(r?' · '+r.Model:''));
    b.setAttribute('aria-pressed',on);
    if(!b.firstChild||b.classList.contains('inQueue')!==on)b.replaceChildren(icon(on?'check':'plus'));
    b.classList.toggle('inQueue',on);
}
function updateQueue(){
    const rows=filteredSet(queue);
    label('queued',rows.length);
    label('scopeCount',rows.length);
    for(const [i,el] of mounted)markQueue(results[i],el.querySelector('.quick'));
    for(const b of document.querySelectorAll('[data-kind]')){
        const k=b.dataset.kind,path=k==='project'?project:roots?.[k];
        const n=k===kind?rows.length:path?read('queue',k,path).size:0;
        let badge=b.querySelector('.queueBadge');
        if(!badge){badge=node('b',null,'queueBadge');b.append(badge);}
        badge.hidden=!n;
        badge.title='待导入清单 · '+n+' 项';
        badge.textContent=n;
    }
    updateSets();
}
function toggleQueue(r){
    if(!r||(!r.CanImport&&!queue.has(key(r))))return;
    if(queue.has(key(r)))queue.delete(key(r));
    else {
        if(filteredSet(queue).length>=200)return notice('单次导入清单最多 200 项，请分批处理。');
        queue.add(key(r));
    }
    save('queue',queue);
    if(scope==='queueScope')draw();
    updateQueue();
    if($('popup').open&&$('popup').classList.contains('queuePanel'))openSet(false);
}
function updateSets(){
    label('compared',filteredSet(comparison).length);
    markQueue(selected,$('quickQueue'));
    if(!selected) return;
    label('addCompare',comparison.has(key(selected))?'移出对比':'加入对比');
    const on=queue.has(key(selected));
    label('addQueue',on?'✓ 已加入 · 移出':'＋ 加入清单');
    $('addQueue').classList.toggle('inQueue',on);
    $('addQueue').disabled=!on&&!selected.CanImport;
}
function select(r,explicit){
    const changed=selected!==r;
    selected=r;
    $('blank').hidden=!!r;
    $('details').hidden=!r;
    selectedIndex=r?results.indexOf(r):-1;
    label('selection',r?'第 '+number(selectedIndex+1)+' 项':'未选择');
    $('previous').disabled=selectedIndex<=0;
    $('nextItem').disabled=!r||selectedIndex===results.length-1;
    $('locate').disabled=!r;
    if(r)cards.setAttribute('aria-activedescendant','item-'+r.Id);
    else cards.removeAttribute('aria-activedescendant');
    for(const [i,el] of mounted)mark(el,results[i]);
    if(!r){stopPreview();return;}
    if(explicit){
        historyKeys.delete(key(r)); historyKeys.add(key(r));
        if(historyKeys.size>100) historyKeys.delete(historyKeys.values().next().value);
        save('history',historyKeys);
    }
    starButton(r,$('favorite'));
    updateSets();
    if(!changed) return;
    label('model',r.Parameters?.型号||r.Model);$('model').title=displayName(r);
    showVersions(r);
    label('tag',r.Format);
    const fst=isFst, existing=kind==='project'&&r.Format==='COJT';
    label('specTitle',fst?'技术参数':'文件信息');
    $('specs').replaceChildren();
    if(fst) for(const f of Object.keys(params)) $('specs').append(node('dt',params[f]),node('dd',value(r,f)));
    else {
        for(const [k,v] of Object.entries(r.Parameters||{}))$('specs').append(node('dt',k),node('dd',v,'wide'));
        if(r.devices){
            $('specs').append(node('dt','设备类型'),node('dd',r.devices.join(' / '),'wide'),
                node('dt',r.definitions?'原型 / 族':'分类说明'),node('dd',r.definitions||r.ClassificationIssue,'wide'));
        }
        $('specs').append(node('dt','库目录'),node('dd',root,'wide'),node('dt','相对目录'),node('dd',r.Folder||'根目录','wide'));
    }
    $('three').disabled=!r.CanPreview;
    $('picture').disabled=!r.HasPicture;
    label('picture',fst?'供应商图片':'模型图片');
    $('dwg').hidden=!fst;
    $('dwg').disabled=!r.HasDrawing;
    $('dwg').title=r.HasDrawing?'用默认 CAD 软件打开 DWG':'未匹配到 DWG 图纸';
    $('import').disabled=!r.CanImport||!project;
    label('import',existing?'插入已有实例 →':'导入到项目 →');
    label('next',!r.HasModel?(r.VersionId?'关联文件已移动，请解除关联并重新选择。':'未找到表中指定的 STEP，请核对供应商文件名。'):
        !r.CanImport?'该格式可三维预览，暂不支持直接导入。':
        !project?'打开目标离线工程后刷新资源库。':
        existing?'确认后在当前场景根节点插入，复用已有 COJT。':'下一步核对原型并分配项目库目录，再导入场景。');
    show((r.CanPreview&&mode!=='photo')||!r.HasPicture?'mesh':'photo');
}

function stopPreview(){
    if(preview){
        clearTimeout(preview.timer);
        preview.controller.abort();
        if(preview.started)send('cancelPreview',{id:preview.id});
        preview=null;
    }
    viewer?.clear();
    $('photo').hidden=$('canvas').hidden=$('viewTools').hidden=true;
    label('state','');
}
function show(tab){
    stopPreview();
    const r=selected;
    active('picture',tab==='photo');
    active('three',tab==='mesh'&&r.CanPreview);
    if(r.HasPicture){
        $('photo').onerror=()=>{if(tab==='photo')label('state','图片不可用，请刷新索引。');};
        $('photo').src='picture/'+r.Id;
        $('photo').hidden=false;
    }
    if(tab==='photo') return;
    if(!r.CanPreview){if(!r.HasPicture)label('state','没有可用预览');return;}
    label('state',r.Format==='CATPRODUCT'?'正在解析装配和零件引用…':'正在读取三维模型…');
    const request=preview={id:r.Id,controller:new AbortController()};
    request.timer=setTimeout(async()=>{
        try{
            let bytes=cached?.id===r.Id?cached.bytes:null;
            if(!bytes){
                request.started=true;
                const response=await fetch('mesh/'+r.Id,{signal:request.controller.signal});
                if(!response.ok)throw Error(await response.text());
                bytes=await response.arrayBuffer();
            }
            if(preview!==request) return;
            viewer??=new LibraryViewer($('canvas'));
            $('canvas').hidden=false;
            const missing=viewer.load(bytes);
            cached=bytes.byteLength<=64*1024*1024?{id:r.Id,bytes}:null;
            $('photo').hidden=true;
            $('viewTools').hidden=false;
            label('state',missing?(r.Format==='STEP'?'有 '+missing+' 个零件定义缺失或不完整':'转换时有 '+missing+' 条警告，请核对模型完整性'):'');
        }catch(e){
            if(preview!==request) return;
            $('canvas').hidden=true;
            label('state','三维预览不可用 · '+e.message);
        }
    },cached?.id===r.Id?0:230);
}

function dialog(title,panel=false){
    const box=$('content'),popup=$('popup');
    if(popup.open&&popup.classList.contains('queuePanel')!==panel)popup.close();
    popup.classList.toggle('queuePanel',panel);
    label('caption',title);label('dialogNotice','');
    box.replaceChildren();
    if(!popup.open)panel?popup.show():popup.showModal();
    return box;
}
function configure(k){
    const vendor=vendors.find(v=>v.Id===k);
    if(vendor)return editVendor(vendor);
    $('popup').close();send('configure',{kind:k});
}
function toggleSet(name,set,max){
    if(!selected) return;
    const id=key(selected);
    if(set.has(id))set.delete(id);
    else if(filteredSet(set).length>=max)return notice('最多可加入 '+max+' 项。');
    else set.add(id);
    save(name,set);
    updateSets();
}
function openSet(compare){
    const box=dialog(names[kind]+(compare?' · 型号对比':' · 待导入清单'),!compare);
    const set=compare?comparison:queue;
    const rows=filteredSet(set);
    if(!rows.length){box.append(node('p',compare?'从详情中加入最多 4 个型号。':'请从当前库加入待导入资源。'));return;}
    const remove=r=>button('移除',()=>{
        if(!compare)return toggleQueue(r);
        set.delete(key(r));save('compare',set);updateSets();openSet(true);
    },'link');
    if(compare){
        const table=node('table');
        function line(title,fn){
            const tr=node('tr');
            tr.append(node('th',title));
            for(const r of rows){
                const cell=node('td');
                cell.append(fn(r));
                tr.append(cell);
            }
            table.append(tr);
        }
        line('型号',displayName);
        line('预览',thumb);
        if(isFst)for(const f of Object.keys(params))line(params[f],r=>value(r,f));
        else {
            for(const f of new Set(rows.flatMap(r=>Object.keys(r.Parameters||{}))))line(f,r=>r.Parameters?.[f]||'—');
            if(rows.some(r=>r.devices))line('设备类型',r=>r.devices?.join(' / ')||'—');
            line('目录',r=>r.Folder||'根目录');line('格式',r=>r.Format);
        }
        line('',remove);
        box.append(table);
    }else{
        for(const r of rows){
            const row=node('div',null,'row');
            const jump=button(displayName(r),()=>{
                $('popup').close();
                if(!results.includes(r)){
                    resetFilters();
                    localStorage.removeItem('lastScope');
                    draw(true);
                }
                go(results.indexOf(r));
                cards.focus({preventScroll:true});
            },'jump ell');
            jump.title=[r.Folder,r.Model,'点击定位'].filter(Boolean).join(' / ');
            row.append(jump,node('b',r.HasModel?r.Format:'缺少模型'),remove(r));
            box.append(row);
        }
        const mixed=kind==='project'&&rows.some(r=>r.Format==='COJT')&&rows.some(r=>r.Format!=='COJT');
        box.append(node('p',mixed?'已有 COJT 和待转换文件需分批导入。':'共 '+rows.length+' 项 · 点击名称定位资源'));
        const go=button('导入到当前项目 →',()=>{$('popup').close();send('import',{ids:rows.map(r=>r.Id)});},'blue');
        go.disabled=mixed||!project||rows.some(r=>!r.CanImport);
        box.append(go);
    }
}
function empty(text,setup){
    const wrap=node('div',text,'empty');
    if(setup) wrap.append(button('选择'+names[kind]+'目录',()=>configure(kind),'blue'));
    $('cards').replaceChildren(wrap);
}
function receive({data:m}){
    switch(m.action){
    case 'focus':jumpTo(items.find(i=>i.Id===m.id));break;
    case 'stations':stationList(m.rows);break;
    case 'notice':case 'error':notice(m.text);break;
    case 'loading':
        restoreSelection=!kind&&m.kind===lastKind;
        ({kind,root,roots,project}=m);
        setVendors(m.suppliers);
        items=[];results=[];selectedIndex=-1;selected=null; mode='mesh';cached=null;
        incoming=null;
        indexed.clear();
        clearChoices();
        stars=read('stars'); historyKeys=read('history'); comparison=read('compare'); queue=read('queue');
        $('popup').close();
        resetFilters();
        const previous=localStorage.getItem('lastScope');
        if(restoreSelection&&scopes.includes(previous))scope=previous;
        localStorage.setItem('lastLibrary',kind);
        localStorage.setItem('lastScope',scope);
        const fst=isFst;
        $('search').placeholder=fst?'搜索型号、变压器或关键词':'搜索名称、设备类型、格式或目录';
        label('filterTitle',fst?'参数筛选':'资源筛选');
        displayList(localStorage.getItem('layout:'+kind)==='list');
        $('guns').hidden=!fst;
        $('folders').hidden=isFst;
        for(const b of document.querySelectorAll('[data-kind]')) b.classList.toggle('active',b.dataset.kind===kind);
        for(const option of [...$('sort').options].slice(1))option.hidden=!isFst;
        $('alert').hidden=true;
        label('root',root||'');$('root').title=root||'';
        label('study',m.study||'尚未打开');
        label('project',project?'当前项目库　'+project:'当前无项目库');$('project').title=project||'';
        label('status','读取中');$('status').className='';
        draw(true);
        updateQueue();
        empty('正在读取资源目录…');
        break;
    case 'empty':case 'failed':
        incoming=null;
        label('status',m.action==='failed'?'读取失败':'未连接');
        empty(m.text||(kind==='project'?'打开 PS 离线工程后刷新索引。':isFst?'请选择包含 data.xls、bmp、dwg 和 step 的菲斯特焊钳目录。':'请选择模型文件所在的目录。'),kind!=='project');
        break;
    case 'catalogBatch':case 'catalog':
        // Publish only complete snapshots. A switch or failure discards any partial index.
        if(!incoming)incoming={rows:[],index:new Map(),types:new Map()};
        for(const r of m.items){
            const fileType=r.Kind!=='supplier'&&r.Extension?.toUpperCase()==='.STP'?'STP':r.Format;
            r.identity=r.VersionId?'version:'+r.VersionId:JSON.stringify([r.Folder,r.Model,fileType]);
            incoming.index.set(r.identity,r);
            indexDevices(r,incoming.types);
            r.search=[r.Model,r.VersionName,Object.entries(r.Parameters||{}).flat().join(' '),r.Type,r.Transformer,r.Flange,r.Motor,r.Arm,r.Folder,r.Format,
                r.devices?.join(' '),r.definitions,r.ClassificationIssue].join(' ').toLowerCase();
            incoming.rows.push(r);
        }
        if(m.action==='catalogBatch'){
            label('status','建立索引 '+number(incoming.rows.length)+' / '+number(m.total));
            break;
        }
        indexed=incoming.index;
        items=incoming.rows;
        indexVersions();
        // Filtering preserves this order, including on each search keystroke.
        items.sort((a,b)=>byModel.compare(a.Model,b.Model)||byModel.compare(a.Folder,b.Folder));
        fillFilters(incoming.types);
        incoming=null;
        label('status','资源库已连接');$('status').className='ok';
        const issues=m.warnings.slice();
        if(isFst){
            
            for(const [prop,name] of [['HasModel','STEP'],['HasDrawing','DWG'],['HasPicture','图片']]){
                const missing=items.filter(i=>!i.VersionId&&!i[prop]).map(r=>r.Model);
                if(missing.length) issues.push(missing.length+' 个型号未匹配 '+name+'：'+missing.join('、'));
            }
        }
        if(issues.length){
            $('alert').hidden=false;
            $('alert').replaceChildren(button('⚠ 文件检查',()=>{
                const box=dialog('资源检查');
                issues.forEach(q=>box.append(node('p',q)));
            }));
        }
        draw(true);
        if(restoreSelection){
            const previousItem=indexed.get([...historyKeys].pop());
            if(previousItem&&results.includes(previousItem)){
                select(previousItem,false);
                reveal(selectedIndex);
            }
            restoreSelection=false;
        }
        updateQueue();
        break;
    }
}
for(const b of document.querySelectorAll('[data-kind]')) b.onclick=()=>send('switch',{kind:b.dataset.kind});
for(const id of scopes) $(id).onclick=()=>{
    const next=scope===id?'':id;
    resetFilters();scope=next;
    localStorage.setItem('lastScope',scope);
    draw(true);
};
for(const id of ['search','filters','sort']) $(id).oninput=()=>draw(true);
$('filters').onsubmit=e=>e.preventDefault();
$('filters').querySelector('button[type=reset]').onclick=e=>{
    e.preventDefault();
    $('filters').reset();
    $('format').value='';
    draw(true);
};
for(const id of ['mode','gridMode']) $(id).onclick=()=>{
    localStorage.setItem('layout:'+kind,id==='mode'?'list':'grid');
    displayList(id==='mode');
};
$('manage').onclick=manage;
$('close').onclick=()=>$('popup').close();
$('addCompare').onclick=()=>toggleSet('compare',comparison,4);
$('quickQueue').onclick=$('addQueue').onclick=()=>toggleQueue(selected);
$('compare').onclick=()=>openSet(true);
$('queue').onclick=()=>$('popup').open?$('popup').close():openSet(false);
$('import').onclick=()=>send('import',{ids:[selected.Id]});
$('capture').onclick=()=>send('capture');
$('refresh').onclick=()=>send('refresh');
$('dwg').onclick=()=>send('drawing',{id:selected.Id});
$('three').onclick=()=>show(mode='mesh');
$('picture').onclick=()=>show(mode='photo');
$('expand').onclick=()=>document.body.classList.toggle('large');
window.onkeydown=e=>{
    if(e.key==='Escape'){
        if($('popup').open){e.preventDefault();$('popup').close();}
        else document.body.classList.remove('large');
    }
    if(e.ctrlKey&&e.key.toLowerCase()==='f'&&!$('popup').open){
        e.preventDefault();$('search').focus();$('search').select();
    }
};
$('resetView').onclick=()=>viewer.reset();
$('zoomIn').onclick=()=>viewer.zoom(1.2);
$('zoomOut').onclick=()=>viewer.zoom(1/1.2);
function setPan(pan){if(viewer)viewer.pan=pan;active('pan',pan);active('rotate',!pan);}
$('pan').onclick=()=>setPan(true);
$('rotate').onclick=()=>setPan(false);
setPan(false);
let cached=null;
host.addEventListener('message',receive);
const scale=$('scale');
scale.value=localStorage.getItem('libraryScale')||'60';
if(!scale.value)scale.value='60';
scale.onchange=()=>{
    localStorage.setItem('libraryScale',scale.value);
    send('scale',{percent:Number(scale.value)});
};
initWorkbench();
send('ready',{kind:lastKind||'project',percent:Number(scale.value)});
