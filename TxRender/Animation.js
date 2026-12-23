// The browser holds pose references for the retained PS samples. Manual seeks still
// request a full mesh check, while playback and encoding never wait for a BVH pass.
let producing=false, preview=null, waitingJob='', renderState=null, film=null;
const cameraKeys=new Map();
const cameraState=()=>({center:center.slice(),radius,zoom,yaw,pitch,psBasis});
function setCamera(c){({center,radius,zoom,yaw,pitch,psBasis}=c);}
function keyStatus(){$('keyCount').textContent=cameraKeys.size?cameraKeys.size+' 个镜头关键帧':'固定镜头';}
function clearCameraKeys(){cameraKeys.clear();keyStatus();}
function trimCameraKeys(){
    for(const id of cameraKeys.keys())if(id<samples[0]?.id)cameraKeys.delete(id);
    keyStatus();
}
$('movie').onclick=()=>{$('movieBar').hidden=!$('movieBar').hidden;};
$('clearKeys').onclick=clearCameraKeys;
$('cameraKey').onclick=()=>{
    if(!samples[cursor]){$('notice').textContent='先载入模型并定位时间轴。';return;}
    cameraKeys.set(samples[cursor].id,cameraState());
    keyStatus();
    $('notice').textContent='已记录 '+seconds(samples[cursor].time)+' 的镜头，定位到另一帧并调整视角可继续记录。';
};

// WebGL transforms are column-major. Use a normalized quaternion and shortest-arc interpolation.
function quaternion(m){
    const t=m[0]+m[4]+m[8];
    if(t>0){
        const s=2*Math.sqrt(t+1);
        return [(m[5]-m[7])/s,(m[6]-m[2])/s,(m[1]-m[3])/s,s/4];
    }
    const i=m[0]>m[4]?(m[0]>m[8]?0:2):(m[4]>m[8]?1:2),j=(i+1)%3,k=(i+2)%3;
    const s=2*Math.sqrt(Math.max(1e-12,1+m[4*i]-m[4*j]-m[4*k]));
    const q=[0,0,0,(m[j*3+k]-m[k*3+j])/s];
    q[i]=s/4;q[j]=(m[i*3+j]+m[j*3+i])/s;q[k]=(m[i*3+k]+m[k*3+i])/s;
    return q;
}
function mixPose(a,b,t){
    if(t<=0 || a===b)return a;
    if(t>=1)return b;
    const p=quaternion(a),q=quaternion(b);
    const d=dot(p,q)+p[3]*q[3],angle=Math.acos(Math.min(1,Math.abs(d)));
    const u=angle<1e-6?1-t:Math.sin((1-t)*angle)/Math.sin(angle);
    const v=(d<0?-1:1)*(angle<1e-6?t:Math.sin(t*angle)/Math.sin(angle));
    const [x,y,z,w]=p.map((e,i)=>e*u+q[i]*v);
    const m=[1-2*(y*y+z*z),2*(x*y+w*z),2*(x*z-w*y),
        2*(x*y-w*z),1-2*(x*x+z*z),2*(y*z+w*x),
        2*(x*z+w*y),2*(y*z-w*x),1-2*(x*x+y*y)];
    for(let i=9;i<a.length;i++)m.push(a[i]+(b[i]-a[i])*t);
    return m;
}
function makeFilm(){
    const frames=[],keys=[],events=[];
    let time=0;
    for(let i=0;i<samples.length;i++){
        const s=samples[i],prev=samples[i-1];
        if(i){
            const delta=Number.isFinite(s.time)&&Number.isFinite(prev.time)?s.time-prev.time:0;
            time+=!s.cut && delta>0?delta:1/30;
        }
        s.at=time;
        if(s.pose)frames.push(s);
        if(s.welds||s.cut)events.push(s);
        const camera=cameraKeys.get(s.id);
        if(camera)keys.push({...camera,at:time});
    }
    return {frames,keys,events,duration:time,rate:Number($('playRate').value),index:0,event:0};
}
function applyKeys(keys,t){
    if(!keys.length)return;
    const i=keys.findIndex(k=>k.at>=t);
    if(i<=0){setCamera(i<0?keys.at(-1):keys[0]);return;}
    const a=keys[i-1],b=keys[i],u=(t-a.at)/(b.at-a.at),k=u*u*(3-2*u);
    setCamera(a);const from=basis().flat();
    setCamera(b);const to=basis().flat(),m=mixPose(from,to,k);
    psBasis=[m.slice(0,3),m.slice(3,6),m.slice(6)];
    center=a.center.map((x,i)=>x+k*(b.center[i]-x));
    radius=a.radius+(b.radius-a.radius)*k;zoom=a.zoom+(b.zoom-a.zoom)*k;
}
function renderAt(f,t){
    const frames=f.frames;
    while(f.index+1<frames.length && frames[f.index+1].at<=t)f.index++;
    const a=frames[f.index],b=frames[f.index+1];
    if(!a)return;
    const k=!b || b.cut?0:Math.max(0,(t-a.at)/(b.at-a.at));
    frame.transforms=k?a.pose.map((p,i)=>mixPose(p,b.pose[i],k)):a.pose;
    if(!preview?.manual)applyKeys(f.keys,t);
    simClock=t;
    while(f.event<f.events.length && f.events[f.event].at<=t){
        const row=f.events[f.event++];
        if(row.cut)welds=[];
        if($('autoWeld').checked && row.welds && t-row.at<2.5)
            for(const p of row.welds)newWeld(p,true,row.at);
    }
    expireWelds(performance.now());
    if(!producing)markMotion();
    draw();
}
function lockView(movie){
    const saved={frame,camera:cameraState(),selected,isolated,focusIndex,welds,simClock,gapBytes,reachPoints,capturing,
        w:canvas.width,h:canvas.height};
    clearTimeout(restoreQuality);restoreQuality=0;
    focusIndex=selected=-1;isolated=false;gapBytes=reachPoints=null;welds=[];
    frame={...frame,hits:[],pairs:[]};
    capturing=!movie;
    uploadContacts();
    drag=null;
    for(const el of document.querySelectorAll('body > header, body > footer, #browser,#lighting,#review,#movieBar,#effects,#timeline'))el.inert=true;
    canvas.inert=producing;
    if(!producing){
        $('timeline').inert=false;
        for(const el of $('timeline').querySelectorAll('button,select,input'))el.inert=el.id!=='playTrack';
    }
    return saved;
}
function unlockView(saved){
    if(!saved)return;
    for(const el of document.querySelectorAll('[inert]'))el.inert=false;
    ({frame,selected,isolated,focusIndex,welds,simClock,gapBytes,reachPoints,capturing}=saved);
    setCamera(saved.camera);
    if(canvas.width!==saved.w)canvas.width=saved.w;
    if(canvas.height!==saved.h)canvas.height=saved.h;
    uploadContacts();draw();describe();updateLegend();
}
function endPreview(){
    cancelAnimationFrame(playback);
    if(!preview)return;
    if(preview.manual)preview.saved.camera=cameraState();
    unlockView(preview.saved);preview=null;
}
function startPreview(now){
    if(!playing || !frame)return;
    const f=makeFilm();
    if(f.frames.length<2){stopReplay();return;}
    const start=samples[cursor].at;
    preview={saved:lockView(true),manual:false};
    function paint(stamp){
        if(!playing || !preview)return;
        const time=Math.min(f.duration,start+Math.max(0,stamp-now)*.001*f.rate);
        while(cursor+1<samples.length && samples[cursor+1].at<=time)cursor++;
        renderAt(f,time);
        showTime(cursor);
        $('status').textContent='流畅回放';
        if(time>=f.duration){stopReplay();seekIndex(samples.length-1);}
        else playback=requestAnimationFrame(paint);
    }
    paint(now);
}

function labeledImage(points,firstNumber){
    const image=document.createElement('canvas');
    image.width=canvas.width; image.height=canvas.height;
    const ctx=image.getContext('2d'),w=image.width,h=image.height;
    ctx.fillStyle='#202f40';ctx.fillRect(0,0,w,h);
    ctx.drawImage(canvas,0,0);
    const occupied=new Set(),step=Math.max(14,Math.min(50,Math.floor(Math.sqrt(w*h/(points.length*1.6)))));
    const cols=Math.floor(w/step),rows=Math.floor(h/step);
    const labels=points.map((p,i)=>{
        const [x,y]=projectPoint(p);
        let best=Infinity,index=-1;
        for(let j=0;j<cols*rows;j++){
            if(occupied.has(j))continue;
            const dx=(j%cols+.5)*step-x,dy=(Math.floor(j/cols)+.5)*step-y;
            const distance=dx*dx+dy*dy;
            if(distance>step*step && distance<best){best=distance;index=j;}
        }
        if(index<0)index=i%(cols*rows);
        occupied.add(index);
        return {n:i+firstNumber,x,y,u:(index%cols+.5)*step,v:(Math.floor(index/cols)+.5)*step};
    });
    for(const {x,y,u,v} of labels){
        ctx.strokeStyle='#ffcf71';ctx.lineWidth=2;ctx.beginPath();ctx.moveTo(x,y);ctx.lineTo(u,v);ctx.stroke();
        ctx.beginPath();ctx.arc(x,y,5,0,Math.PI*2);ctx.fillStyle='#ff423b';ctx.fill();ctx.stroke();
    }
    ctx.textAlign='center';ctx.textBaseline='middle';
    for(const {u,v,n} of labels){
        ctx.beginPath();ctx.arc(u,v,step*.45,0,Math.PI*2);ctx.fillStyle='#9e2922';ctx.fill();
        ctx.strokeStyle='white';ctx.stroke();ctx.fillStyle='white';ctx.font='bold '+Math.floor(step*.42)+'px Arial';
        ctx.fillText(String(n),u,v+1,step*.78);
    }
    return image.toDataURL().split(',')[1];
}
function atlasShot(job){
    canvas.width=1920;canvas.height=1200;
    if(job.kind==='overview'){
        frame.pairs=[{members:new Set(job.indices),faces:[]}];
        focusIndex=0;
        fit();
        for(const p of job.points)radius=Math.max(radius,Math.hypot(...sub(p,center))*1.1);
        draw();
        return labeledImage(job.points,1);
    }
    const s=job.site;
    frame.transforms=renderState.frame.transforms.slice();
    s.indices.forEach((id,i)=>frame.transforms[id]=s.poses[i]);
    frame.pairs=[{members:new Set(s.indices),faces:s.faces}];
    frame.hits=s.faces;
    focusIndex=0;isolated=false;uploadContacts();
    // Fit only the same two geometries that supplied the contact marker.
    fit();
    bestView();
    return labeledImage([s.point],job.index);
}
function output(kind){
    if(!frame || waitingJob || producing || playing || changingScope)return;
    if(kind==='video' && samples.filter(s=>s.pose).length<2){
        $('notice').textContent='请先在当前 PS 工程中播放仿真，至少记录两个位姿。';return;
    }
    waitingJob=kind;
    send('freeze');
}
function beginOutput(){
    const kind=waitingJob;
    if(!kind || !samples.length || !frame)return;
    waitingJob='';
    producing=true;
    film=makeFilm();
    renderState=lockView(kind==='video');
    $('job').hidden=false;$('jobProgress').removeAttribute('value');
    $('jobText').textContent=kind==='video'?'正在初始化视频编码器…':'正在按零部件对汇总历史干涉…';
    const fps=Number($('fps').value),width=Number($('movieSize').value);
    if(kind==='video'){
        canvas.width=width;canvas.height=width*9/16;
    }
    send('produce:'+JSON.stringify({kind,width,fps,last:samples.at(-1).id,frames:Math.max(2,Math.round(film.duration*fps/film.rate))}));
}
function productionMessage(data){
    if(data.type==='pause' && data.paused && waitingJob)queueMicrotask(beginOutput);
    if(data.type==='reset'){
        waitingJob='';producing=false;renderState=film=null;
        $('job').hidden=true;
        for(const el of document.querySelectorAll('[inert]'))el.inert=false;
    }
    if(data.type==='produced'){
        producing=false;
        unlockView(renderState);renderState=film=null;
        $('job').hidden=true;$('notice').textContent=data.text;
        showTime(cursor);
        return true;
    }
    if(data.type!=='shot')return false;
    const job=data.payload;
    let result;
    try{
        if(!producing || !frame)throw Error('视窗已关闭。');
        $('jobProgress').max=job.total;$('jobProgress').value=job.index||0;
        $('jobText').textContent=(job.kind==='video'?'编码视频':'生成零部件报告')+' · '+(job.index||0)+' / '+job.total;
        if(job.kind==='video'){
            renderAt(film,film.duration*job.index/Math.max(1,job.total-1));
            result=canvas.toDataURL('image/png').split(',')[1];
        }else result=atlasShot(job);
        if(gl.getError()!==gl.NO_ERROR)throw Error('绘制失败，请降低分辨率。');
    }catch(e){result='error:'+e.message;}
    send('pixels:'+data.serial+':'+result);
    return true;
}
$('abortJob').onclick=()=>send('abort');
$('encode').onclick=()=>output('video');
$('series').onclick=()=>output('series');
