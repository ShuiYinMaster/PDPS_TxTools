// Playback is local to the renderer. Each seek waits for a recomputed contact frame.
let samples=[], cursor=-1, playback=0, playing=false, draggingTime=false, replaying=false;
let simClock=null, syncFrozen=false;
let historyTrimmed=false;
const seconds=t=>Number.isFinite(t)?t.toFixed(4)+' s':'无仿真时间';
function stopReplay(){
    playing=false;
    endPreview();
    $('playTrack').textContent='回放';
}
function resetTimeline(){
    stopReplay();
    clearCameraKeys();
    $('series').disabled=true;
    historyTrimmed=false;
    $('clipRange').textContent='请先播放 PS 仿真';
    samples=[];cursor=-1;draggingTime=replaying=false;simClock=null;
    $('timeline').hidden=true;
    $('eventList').replaceChildren(new Option('干涉记录',''));
}
function seekIndex(i){
    if(!samples[i]){stopReplay();return;}
    send('timeline:'+samples[i].id);
}
function showTime(i){
    const row=samples[i];
    if(!row)return;
    $('scrub').value=i;
    $('simTime').textContent=seconds(row.time);
    $('simTime').title='第 '+(i+1)+' / '+samples.length+' 帧';
    $('trackState').textContent=(row.estimated?'推算接触':replaying?'历史帧':syncFrozen?'已冻结':'实时')+' · '+row.pairs+' 对';
    $('trackState').classList.toggle('danger',row.pairs>0);
    $('prevFrame').disabled=i===0;
    $('nextFrame').disabled=i===samples.length-1;
    $('playTrack').disabled=samples.length<2;
}
function paintTimeline(){
    const strip=$('intervals'),w=strip.width=Math.max(1,strip.clientWidth),ctx=strip.getContext('2d');
    const scale=(w-1)/Math.max(1,samples.length-1);
    let uncertain=0, events=0;
    ctx.fillStyle='#304557';ctx.fillRect(0,0,w,9);
    for(let i=0;i<samples.length;i++){
        const s=samples[i];
        if(s.incomplete)uncertain++;
        if(s.a>=0)events++;
        if(!s.incomplete && !s.pairs && !s.cut)continue;
        ctx.fillStyle=s.incomplete?'#ffbd56':s.estimated?'#ff774c':s.pairs?'#ef5061':'#a0b7c8';
        ctx.fillRect(Math.floor(i*scale),0,Math.max(2,Math.ceil(scale)),9);
    }
    $('uncertain').hidden=!uncertain;
    $('uncertain').textContent=uncertain+' 段未确认';
    $('firstHit').disabled=!samples.some(s=>s.pairs);
    $('eventList').options[0].text='干涉记录 · '+events;
    $('eventList').disabled=!events;
}
function addSamples(data){
    if(data.reset)resetTimeline();
    $('timeline').hidden=false;
    $('sweep').checked=data.continuous;
    const list=$('eventList');
    for(const row of data.rows){
        if(!row.estimated || row.cut)row.pose=frame.transforms;
        samples.push(row);
        if(row.a>=0){
            const pair=scene.meshes[row.a].name+' × '+scene.meshes[row.b].name;
            list.add(new Option(seconds(row.time)+(row.estimated?' · 推算':'')+' · '+pair,String(row.id)));
        }
    }
    while(samples.length && samples[0].id<data.first){samples.shift();historyTrimmed=true;}
    const range=seconds(samples[0]?.time)+' — '+seconds(samples.at(-1)?.time);
    $('clipRange').textContent=(historyTrimmed?'前段已移出缓存 · ':'')+range+' · 按回放倍速输出';
    $('series').title='按零部件对汇总，每对只列一次 · 历史区间 '+range+(historyTrimmed?'，前段已移出缓存':'');
    trimCameraKeys();
    $('series').disabled=!samples.some(s=>s.pairs>0);
    while(list.options.length>1 && Number(list.options[1].value)<data.first)list.remove(1);
    $('scrub').max=samples.length-1;
    cursor=samples.length-1;
    replaying=false;
    if(!draggingTime)showTime(cursor);
    paintTimeline();
    const last=samples[cursor];
    if(last && simClock!==last.time){
        simClock=last.time;
        if(welds.some(w=>w.automatic)){expireWelds(performance.now());draw();}
    }
}
function acceptTime(data){
    if(data.changed){
        const poses=frame.transforms.slice();
        data.changed.forEach((index,i)=>poses[index]=data.transforms[i]);
        data.transforms=poses;
    }
    simClock=data.time;
    if(!data.replayId){
        if(replaying || data.cut)welds=welds.filter(w=>!w.automatic);
        expireWelds(performance.now());
        return;
    }
    cursor=samples.findIndex(s=>s.id===data.replayId);
    replaying=true;
    welds=welds.filter(w=>!w.automatic);
    if(cursor<0){stopReplay();return;}
    if($('autoWeld').checked){
        const events=[];
        for(let i=cursor;i>=0;i--){
            const s=samples[i];
            if(i!==cursor && (!Number.isFinite(simClock) || !Number.isFinite(s.time) || simClock-s.time>=2.5))break;
            if(s.welds)events.unshift(s);
            if(s.cut || events.length>=6)break;
        }
        for(const s of events)for(const point of s.welds)newWeld(point,true,s.time);
    }
    showTime(cursor);
    $('status').textContent='本地回看';
    if(!playing)return;
    playback=requestAnimationFrame(startPreview);
}
function timelineMessage(data){
    if(data.type==='track'){addSamples(data);return true;}
    if(data.type==='trackError'){
        stopReplay();$('notice').textContent=data.text;return true;
    }
    if(data.type==='reset')syncFrozen=false;
    if(data.type==='scopePending'){resetTimeline();welds=welds.filter(w=>!w.automatic);}
    if(data.type==='pause'){
        syncFrozen=data.paused;
        if(!data.replay)stopReplay();
        if(data.replay && $('gap').value!=='0')clearGap();
        showTime(cursor);
    }
    return false;
}
$('scrub').oninput=()=>{stopReplay();draggingTime=true;showTime(Number($('scrub').value));};
$('scrub').onchange=()=>{draggingTime=false;seekIndex(Number($('scrub').value));};
$('scrub').onblur=()=>{draggingTime=false;};
$('prevFrame').onclick=()=>{stopReplay();seekIndex(cursor-1);};
$('nextFrame').onclick=()=>{stopReplay();seekIndex(cursor+1);};
$('firstHit').onclick=()=>{stopReplay();seekIndex(samples.findIndex(s=>s.pairs));};
$('eventList').onchange=()=>{
    stopReplay();
    if($('eventList').value)send('timeline:'+$('eventList').value);
    $('eventList').value='';
};
$('playTrack').onclick=()=>{
    if(playing){stopReplay();seekIndex(cursor);return;}
    playing=true;$('playTrack').textContent='暂停回放';
    seekIndex(cursor===samples.length-1?0:cursor);
};
$('resumeLive').onclick=()=>{stopReplay();send('timeline:live');};
$('clearTrack').onclick=()=>{stopReplay();send('timeline:clear');};
$('sweep').onchange=()=>send($('sweep').checked?'timeline:on':'timeline:off');
window.addEventListener('resize',()=>{if(samples.length)paintTimeline();});
