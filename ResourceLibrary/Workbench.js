'use strict';

function displayName(r){return (r.Parameters?.型号||r.Model)+(r.VersionName?' · '+r.VersionName:'');}
function jumpTo(r){
    if(!r)return notice('未找到所选资源，请刷新。');
    $('popup').close();
    if(!results.includes(r)){
        resetFilters();
        localStorage.removeItem('lastScope');
        draw(true);
    }
    go(results.indexOf(r));
    cards.focus({preventScroll:true});
}
function resourceMenu(e,r){
    e.preventDefault();
    if(!r||$('popup').open)return;
    const menu=$('context');
    const entry=(name,image,action,disabled=false)=>{
        const b=button(name,()=>{menu.hidden=true;action();});
        b.prepend(icon(image));
        b.disabled=disabled;
        b.setAttribute('role','menuitem');
        menu.append(b);
    };
    menu.replaceChildren();
    entry('打开文件所在位置','folder',()=>send('reveal',{id:r.Id}),!r.HasModel);
    entry(queue.has(key(r))?'移出清单':'加入清单','tray',()=>toggleQueue(r),!r.CanImport&&!queue.has(key(r)));
    entry(stars.has(key(r))?'取消收藏':'加入收藏','star',()=>{
        const target=key(r);
        if(stars.has(target))stars.delete(target);else stars.add(target);
        save('stars',stars);draw();
    });
    if(vendors.some(v=>v.Id===kind))entry('关联 PS 模型','layers',()=>bindModel(r));
    menu.hidden=false;
    menu.style.left=Math.max(4,Math.min(e.clientX,innerWidth-menu.offsetWidth-6))+'px';
    menu.style.top=Math.max(4,Math.min(e.clientY,innerHeight-menu.offsetHeight-6))+'px';
    menu.querySelector('button:enabled')?.focus({preventScroll:true});
}

function setVendors(profiles){
    $('context').hidden=true;
    vendors=profiles??[{Id:'supplier',Name:'菲斯特焊钳',Fst:true,Category:'焊钳',Path:roots.supplier}];
    const tree=$('vendors');
    tree.replaceChildren();
    for(const v of vendors){
        names[v.Id]=v.Name;
        roots[v.Id]=v.Path;
        const b=button('',()=>send('switch',{kind:v.Id}));
        b.dataset.kind=v.Id;
        b.title=v.Name+' · '+v.Category+'\n'+(v.Path||'尚未设置目录');
        b.append(icon('cube'),node('span',v.Name,'ell'),node('small',v.Category,'category ell'));
        tree.append(b);
    }
    const current=vendors.find(v=>v.Id===kind);
    isFst=!!current?.Fst;
    if(current)$('vendorTree').open=true;
    $('versions').hidden=true;
}
function confirmButton(labelText,action){
    return button(labelText,e=>{
        const b=e.currentTarget;
        if(b.classList.contains('confirm'))return action();
        b.textContent='确认'+labelText;
        b.classList.add('confirm');
        setTimeout(()=>{b.textContent=labelText;b.classList.remove('confirm');},3500);
    });
}
function inputBox(hint,value='',max=64){
    const field=node('input');
    field.placeholder=hint;
    field.value=value;
    field.maxLength=max;
    field.setAttribute('aria-label',hint);
    return field;
}
function section(box,title){
    const line=node('div',null,'sectionTitle');
    line.append(node('h3',title));
    box.append(line);
    return line;
}
function manage(){
    const box=dialog('库管理');
    for(const k of ['personal','shared']){
        const row=node('div',null,'row');
        row.append(node('strong',names[k]),node('span',roots[k]||'尚未设置'),button('选择目录',()=>configure(k),'link'));
        box.append(row);
    }
    section(box,'供应商库').append(button('＋ 添加库',()=>editVendor(),'blue'));
    for(const v of vendors){
        const row=node('div',null,'row');
        row.append(node('strong',v.Name),node('b',v.Category),node('span',v.Path||'尚未设置'),
            button('编辑',()=>editVendor(v),'link'),confirmButton('移除',()=>send('supplierRemove',{kind:v.Id})));
        box.append(row);
    }
    box.append(node('p','移除库只清除本机配置及其模型关联，保留磁盘文件。'));
}
function editVendor(v={}){
    const box=dialog(v.Id?'编辑供应商库':'添加供应商库');
    const name=inputBox('库名称，如某品牌机器人',v.Name);
    const category=inputBox('分类',v.Category||'机器人',24);
    category.setAttribute('list','categories');
    const list=node('datalist');
    list.id='categories';
    for(const text of ['机器人','焊钳','非标件','夹具','抓手','通用'])list.append(new Option(text,text));
    const adapter=node('select');
    adapter.append(new Option('模型目录 · 递归扫描','folder'),new Option('模型与参数 · catalog.csv','csv'),new Option('菲斯特兼容 · data.xls','fst'));
    adapter.value=v.Fst?'fst':v.Csv?'csv':'folder';
    for(const [caption,field] of [['库名称',name],['分类（可自定义）',category],['读取方式',adapter]]){
        const row=node('label',caption,'editField');
        row.append(field);
        box.append(row);
    }
    const hint=node('p');
    adapter.onchange=()=>hint.textContent=adapter.value==='csv'?'UTF-8 表格首行示例　路径,型号,负载,臂展　路径填写相对文件名或 COJT 文件夹名。':
        adapter.value==='fst'?'选择包含 data.xls、step、bmp 和 dwg 的菲斯特兼容目录。':'机器人和非标件可直接选择模型目录，支持 COJT、JT、STEP 等格式。';
    adapter.onchange();
    box.append(list,hint);
    if(v.Path)box.append(node('p',v.Path));
    const save=pick=>{
        if(!name.value.trim())return name.focus();
        send('supplierSave',{name:name.value.trim(),category:category.value,kind:v.Id,fst:adapter.value==='fst',csv:adapter.value==='csv',pick});
    };
    const actions=node('div',null,'row');
    actions.append(button('返回',manage));
    if(v.Path)actions.append(button('保存',()=>save(false),'link'));
    actions.append(button((v.Path?'更换':'选择')+'目录并保存',()=>save(true),'blue'));
    box.append(actions);
    name.focus();
}
const versionsById=new Map();
function indexVersions(){
    versionsById.clear();
    if(!vendors.some(v=>v.Id===kind))return;
    for(const r of items)if(!r.ParentId)versionsById.set(r.Id,[r]);
    for(const r of items)if(r.ParentId)versionsById.get(r.ParentId)?.push(r);
}
function showVersions(r){
    const group=versionsById.get(r.ParentId||r.Id);
    $('versions').hidden=!group;
    if(!group)return;
    const picker=$('version');
    picker.replaceChildren();
    for(const v of group)picker.append(new Option((v.VersionName||'供应商原件')+' · '+v.Format+(v.HasModel?'':'（不可用）'),v.Id));
    picker.value=r.Id;
    picker.onchange=()=>jumpTo(group.find(v=>v.Id===picker.value));
    $('unlink').hidden=!r.VersionId;
    $('unlink').onclick=()=>{
        const box=dialog('解除版本关联');
        box.append(node('p',displayName(r)+' · 仅移除本地关联，保留模型文件。'),
            button('解除关联',()=>send('unlink',{id:r.Id}),'blue'));
    };
}
function bindModel(r){
    const box=dialog('关联 PS 模型');
    const version=inputBox('版本名称，如 2026 生产版','',48);
    const row=node('div',null,'row');
    const choose=cojt=>{
        if(!version.value.trim())return version.focus();
        send('link',{id:r.Id,name:version.value.trim(),cojt});
    };
    row.append(version,button('选择 JT',()=>choose(false),'link'),button('选择 COJT',()=>choose(true),'blue'));
    box.append(node('p',r.Model+' · 关联后可切换版本、预览及加入清单。导入时仍须使用当前项目库。'),row);
    version.focus();
}

function stationList(rows){
    const box=dialog('组合与工位');
    let kits=JSON.parse(localStorage.getItem(storeKey('kits'))||'[]');
    const persist=()=>localStorage.setItem(storeKey('kits'),JSON.stringify(kits));
    section(box,'资源组合 · '+names[kind]);
    const current=filteredSet(queue);
    const title=inputBox('组合名称');
    const add=button('保存当前清单（'+current.length+'）',()=>{
        const name=title.value.trim();
        if(!name)return title.focus();
        if(kits.some(k=>k.name===name))return notice('组合名称已存在。');
        kits.push({name,keys:current.map(key)});
        persist();stationList(rows);
    },'blue');
    add.disabled=!current.length;
    const form=node('div',null,'row');
    form.append(title,add);box.append(form);
    for(const kit of kits){
        const members=kit.keys.map(k=>indexed.get(k));
        const missing=members.filter(r=>!r?.CanImport).length;
        const row=node('div',null,'row');
        const apply=button('加入清单',()=>{
            const merged=new Set([...queue,...kit.keys]);
            if(filteredSet(merged).length>200)return notice('合并后超过清单的 200 项上限。');
            save('queue',merged);queue=merged;
            if(scope==='queueScope')draw();
            updateQueue();openSet(false);
        },'link');
        apply.disabled=!!missing;
        row.append(node('span',kit.name),node('b',missing?missing+' 项不可用':kit.keys.length+' 项'),apply,
            confirmButton('删除',()=>{kits=kits.filter(k=>k!==kit);persist();stationList(rows);}));
        row.title=members.map(r=>r?displayName(r):'已失效').join('\n');
        box.append(row);
    }
    section(box,'工位模板 · '+($('study').textContent||'当前工程'));
    box.append(node('p','保存项目库 COJT 实例相对于工位基准的位置和姿态。插入时可另选基准。'));
    const capture=button('从场景创建工位模板',()=>{$('popup').close();send('captureStation');},'blue');
    capture.disabled=!project;
    box.append(capture);
    for(const s of rows){
        const row=node('div',null,'row');
        row.append(node('span',s.name),node('b',s.count+' 个实例'),
            button('选择基准并插入',()=>{$('popup').close();send('place',{id:s.id});},'link'),
            confirmButton('删除',()=>send('forgetStation',{id:s.id})));
        box.append(row);
    }
}

function gunAnalysis(){
    const box=dialog('焊钳分析');
    section(box,'参数选型');
    if(isFst||items.some(i=>i.Parameters&&['Depth','Width','Force','Stroke'].some(k=>i[k]!=null))){
        const candidates=[...new Map(results.filter(r=>r.CanImport).map(r=>[r.ParentId||r.Id,r])).values()];
        box.append(node('p','在当前筛选结果中，按满足最低要求后的平均相对余量从小到大排序。缺少所需参数的型号不参与。'));
        const requirements=node('div',null,'requirements');
        const fields=['Depth','Width','Force','Stroke'].map(f=>{
            const control=inputBox('最低值',$(f+'Min').value);
            control.type='number';control.min='0';control.step='any';
            const item=node('label',params[f]+' · '+units[f]);
            item.append(control);requirements.append(item);
            return [f,control];
        });
        const output=node('div',null,'ranking');
        const rank=()=>{
            output.replaceChildren();
            if(fields.some(([,c])=>!c.validity.valid))return output.append(node('p','请填写非负数。'));
            const limits=fields.filter(([,c])=>c.valueAsNumber>0).map(([f,c])=>[f,c.valueAsNumber]);
            if(!limits.length)return output.append(node('p','请填写至少一项大于零的最低值。'));
            const ranked=candidates.filter(r=>limits.every(([f,min])=>Number.isFinite(r[f])&&r[f]>=min))
                .map(r=>({r,margin:limits.reduce((s,[f,min])=>s+(r[f]-min)/min,0)/limits.length}))
                .sort((a,b)=>a.margin-b.margin||byModel.compare(a.r.Model,b.r.Model));
            output.append(node('p','符合条件 '+ranked.length+' 个 · 显示前 10 个。余量不代表可达性或无干涉。'));
            for(const {r,margin} of ranked.slice(0,10)){
                const row=node('div',null,'row');
                row.append(button(displayName(r),()=>jumpTo(r),'link'),node('span',limits.map(([f])=>params[f]+' '+value(r,f)).join(' · ')),
                    node('b','余量 '+(margin*100).toFixed(1)+'%'));
                output.append(row);
            }
        };
        box.append(requirements,button('计算候选型号',rank,'blue'),output);
    }else{
        box.append(node('p','参数选型需要带喉深、喉宽、加压力和行程数据的供应商库。'));
        for(const v of vendors.filter(v=>v.Fst||v.Csv))box.append(button('打开 '+v.Name,()=>send('switch',{kind:v.Id}),'link'));
    }
    section(box,'PS 干涉与焊点覆盖');
    box.append(node('p','在当前工程中拾取已定义 TCP 的焊钳、焊点和障碍物。以临时副本按焊点姿态检查接触和碰撞，不计算机器人逆解或运动轨迹。'));
    const start=button('选择场景对象并验证',()=>{$('popup').close();send('coverage');},'blue');
    start.disabled=!project;
    box.append(start);
}
function initWorkbench(){
    $('bind').onclick=()=>bindModel(selected);
    $('newVendor').onclick=()=>editVendor();
    $('templates').onclick=()=>send('stations');
    $('analysis').onclick=gunAnalysis;
    $('model').oncontextmenu=e=>resourceMenu(e,selected);
    $('cards').addEventListener('keydown',e=>{
        if(selected&&(e.key==='ContextMenu'||(e.shiftKey&&e.key==='F10'))){
            e.preventDefault();
            reveal(selectedIndex);
            const rect=mounted.get(selectedIndex).getBoundingClientRect();
            resourceMenu({preventDefault(){},clientX:rect.left+35,clientY:rect.top+20},selected);
        }
    });
    const menu=$('context');
    const close=()=>menu.hidden=true;
    document.addEventListener('pointerdown',e=>{if(!menu.contains(e.target))close();});
    document.addEventListener('scroll',close,true);
    window.addEventListener('resize',close);
    window.addEventListener('blur',close);
    menu.onkeydown=e=>{
        if(e.key==='Escape'){e.stopPropagation();close();cards.focus({preventScroll:true});}
        if(e.key==='ArrowDown'||e.key==='ArrowUp'){
            e.preventDefault();
            const entries=[...menu.querySelectorAll('button:enabled')];
            entries[(entries.indexOf(document.activeElement)+(e.key==='ArrowDown'?1:-1)+entries.length)%entries.length].focus();
        }
    };
}
