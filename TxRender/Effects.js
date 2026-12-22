// World units are millimetres, with PS Z up. Overlays never enter the face-ID pass.
let welds=[], reachPoints=null, gapBytes=null, gapRange=0, capturing=false;
let animation=0, lastPaint=0;
function initParticles(){
    renderer.particles=linkPass(`#version 300 es
        layout(location=0) in vec4 particle;
        layout(location=1) in vec4 colour;
        out vec4 tint;
        uniform mat3 camera;
        uniform vec3 projection;
        uniform float pixels;
        void main(){
            gl_Position=vec4((camera*particle.xyz)*projection,1.);
            gl_PointSize=clamp(particle.w*pixels,2.,168.);
            tint=colour;
        }`,`#version 300 es
        precision highp float;
        uniform highp sampler2D depthMap;
        uniform vec2 px;
        uniform int mode;
        in vec4 tint;
        out vec4 color;
        void main(){
            float d=length(gl_PointCoord-.5)*2.;
            if(d>=1.) discard;
            bool behind=gl_FragCoord.z>texture(depthMap,gl_FragCoord.xy*px).r+.00001;
            if(behind && mode!=0) discard;
            float a=(mode==1?pow(1.-d,1.7):1.-smoothstep(.18,1.,d));
            if(mode==2) a*=.62+.38*sin(13.*gl_PointCoord.x+cos(gl_PointCoord.y*17.));
            color=vec4(tint.rgb,a*tint.a*(behind ? .13 : 1.));
        }`);
    renderer.points=gl.createBuffer();
    renderer.particleArray=gl.createVertexArray();
    gl.bindVertexArray(renderer.particleArray);
    gl.bindBuffer(gl.ARRAY_BUFFER,renderer.points);
    for(let i=0;i<2;i++){
        gl.enableVertexAttribArray(i);
        gl.vertexAttribPointer(i,4,gl.FLOAT,false,32,16*i);
    }
    gl.bindVertexArray(null);
    gl.bindBuffer(gl.ARRAY_BUFFER,buffer);
}
function ageOf(w,now){
    return Number.isFinite(w.time) && Number.isFinite(simClock)?(simClock-w.time)*1000:now-w.start;
}
function expireWelds(now){
    welds=welds.filter(w=>ageOf(w,now)>=0 && ageOf(w,now)<($('smoke').checked?2500:720));
}
function newWeld(point,automatic=false,time=simClock){
    if(!frame || point.length!==3 || !point.every(Number.isFinite))return;
    // Rebuilding a historical frame must not change the trajectories of existing sparks.
    let seed=point.reduce((s,x)=>Math.imul(s,31)+Math.round(x*100),Math.round((time||0)*1000));
    const random=automatic?()=>((seed=(Math.imul(seed,1664525)+1013904223)>>>0)/4294967296):Math.random;
    const sparks=Array.from({length:88},()=>{
        const a=random()*6.283, speed=320+random()*1800;
        return [Math.cos(a)*speed,Math.sin(a)*speed,random()*2100-330,.17+random()*.46];
    });
    welds.push({point,sparks,automatic,time:automatic?time:null,start:performance.now()});
    if(welds.length>6) welds.shift();
    if(!animation && (!automatic || !Number.isFinite(time))) animation=requestAnimationFrame(animate);
}
function animate(now){
    animation=0;
    if(!frame)return;
    if(now-lastPaint>=30){
        expireWelds(now);
        draw(); lastPaint=now;
    }
    if(welds.some(w=>!Number.isFinite(w.time))) animation=requestAnimationFrame(animate);
}
function sendLights(ids){
    const data=new Float32Array(6*4);
    if(!ids && !capturing && $('flash').checked){
        const camera=basis(), now=performance.now();
        welds.forEach((w,i)=>{
            const age=ageOf(w,now)/1000;
            if(age>.36)return;
            const v=sub(w.point,center);
            for(let k=0;k<3;k++) data[i*4+k]=dot(v,camera[k]);
            data[i*4+3]=Math.exp(-age*9)*(.9+.1*Math.cos(age*135));
        });
    }
    gl.uniform4fv(uniforms.lights,data);
}
function renderParticles(unit){
    if(capturing || (!welds.length && !reachPoints))return;
    const r=renderer,p=r.particles;
    gl.useProgram(p);
    gl.bindVertexArray(r.particleArray);
    gl.bindBuffer(gl.ARRAY_BUFFER,r.points);
    bindMap(p,'depthMap',r.depth,3);
    gl.uniform2f(gl.getUniformLocation(p,'px'),1/r.w,1/r.h);
    const [x,y,z]=basis();
    gl.uniformMatrix3fv(gl.getUniformLocation(p,'camera'),false,[x[0],y[0],z[0],x[1],y[1],z[1],x[2],y[2],z[2]]);
    gl.uniform3f(gl.getUniformLocation(p,'projection'),unit/r.w,unit/r.h,-1/(8*radius));
    gl.uniform1f(gl.getUniformLocation(p,'pixels'),unit*.5);
    gl.enable(gl.BLEND);
    const cloud=[],smoke=[],sparks=[];
    const emit=(list,v,size,c)=>list.push(v[0]-center[0],v[1]-center[1],v[2]-center[2],size,...c);
    if(reachPoints) {
        for(let i=0;i<reachPoints.length;i+=3)
            emit(cloud,reachPoints.slice(i,i+3),Math.min(155,35/unit),[.12,.85,.91,.22]);
    }
    const now=performance.now();
    for(const w of welds){
        const t=Math.max(0,ageOf(w,now)/1000);
        if($('flash').checked && t<.28) emit(sparks,w.point,165,[.68,.84,1,Math.exp(-9*t)]);
        if($('sparks').checked) for(const [vx,vy,vz,life] of w.sparks){
            if(t>=life) continue;
            for(let j=0;j<6;j++){
                const a=t-j*.0024;
                if(a<0)break;
                emit(sparks,add(w.point,[vx*a,vy*a,vz*a-4905*a*a]),Math.max(6,9/unit),
                    [1,.38+.49*(1-t/life),.07,(1-t/life)*(1-j/6)]);
            }
        }
        if($('smoke').checked) for(let j=0;j<18;j++){
            const a=t-j*.025;
            if(a<0 || a>=2)continue;
            const v=add(w.point,[a*(85+46*Math.sin(j*5+a)),a*46*Math.cos(j+a*4),a*(200+60*Math.sin(j))]);
            emit(smoke,v,65+a*210,[.67,.73,.78,.14*Math.sin(Math.PI*a/2)]);
        }
    }
    for(const [mode,list] of [[0,cloud],[2,smoke],[1,sparks]]){
        if(!list.length) continue;
        gl.uniform1i(gl.getUniformLocation(p,'mode'),mode);
        gl.blendFuncSeparate(gl.SRC_ALPHA,mode===1?gl.ONE:gl.ONE_MINUS_SRC_ALPHA,gl.ZERO,gl.ONE);
        gl.bufferData(gl.ARRAY_BUFFER,new Float32Array(list),gl.STREAM_DRAW);
        gl.drawArrays(gl.POINTS,0,list.length/8);
    }
    gl.disable(gl.BLEND);
    gl.bindVertexArray(null);
}
function dot(a,b){ return a[0]*b[0]+a[1]*b[1]+a[2]*b[2]; }
function previewWeld(){
    if(selected<0 || !frame){$('notice').textContent='先单击任意三角面，再点选面试焊。'; return;}
    const i=scene.meshes.findIndex(m=>selected>=m.first && selected<m.first+m.count);
    const m=frame.transforms[i], point=m.slice(9);
    for(let j=selected*9;j<selected*9+9;j+=3)
        for(let k=0;k<3;k++) point[k]+=(positions[j]*m[k]+positions[j+1]*m[k+3]+positions[j+2]*m[k+6])/3;
    newWeld(point);
}
function clearGap(){
    gapBytes=null; gapRange=0;
    $('gap').value='0'; $('scale').hidden=true;
    if(frame){uploadContacts();draw();describe();}
}
function effectMessage(data){
    switch(data.type){
        case 'gap':
            if(data.number!==frame?.number || data.range!==Number($('gap').value))break;
            gapBytes=Uint8Array.from(atob(data.values),c=>c.charCodeAt(0));
            gapRange=data.range;
            $('scale').hidden=false;
            $('far').textContent=gapRange+' mm';
            $('notice').textContent='冻结帧 · 颜色表示当前检查范围内三角面到对侧的最近间隙，红色为接触。';
            uploadContacts();draw();describe();
            break;
        case 'gapError':clearGap(); $('notice').textContent=data.text; break;
        case 'reach':
            if(!$('reach').checked) break;
            reachPoints=data.points;
            $('notice').textContent=data.name+' · '+reachPoints.length/3+' 个 TCP 采样点，未校验碰撞和目标姿态。';
            draw();
            break;
        case 'reachError':
            $('reach').checked=false; $('notice').textContent=data.text; break;
        default:return false;
    }
    return true;
}
function resetEffects(){
    cancelAnimationFrame(animation); animation=0;
    welds=[]; reachPoints=null; gapBytes=null; gapRange=0;
    $('reach').checked=false; $('gap').value='0'; $('scale').hidden=true;
    $('lodCount').textContent='';
}
$('options').onclick=()=>{ $('effects').hidden=!$('effects').hidden; };
$('preview').onclick=previewWeld;
$('autoWeld').onchange=()=>{
    const on=$('autoWeld').checked;
    send(on?'weld:on':'weld:off');
    if(!on){
        welds=welds.filter(w=>!w.automatic);
        if(frame)draw();
    }
};
for(const k of ['ground','ao','shadow','contours','aa','lod','fastPreview','sparks','smoke','flash'])
    $(k).onchange=()=>{if(frame)draw();};
$('gap').onchange=()=>{
    if(!frame){clearGap();return;}
    const value=$('gap').value;
    if(value==='0'){clearGap();$('notice').textContent='';}
    else {
        gapBytes=null; gapRange=0; $('scale').hidden=true;
        uploadContacts();draw();
        $('notice').textContent='正在计算原始网格间隙…';
    }
    send('gap:'+value);
};
$('reach').onchange=()=>{
    if(!frame){$('reach').checked=false;return;}
    const on=$('reach').checked;
    if(!on){reachPoints=null;draw();}
    $('notice').textContent=on?'正在按关节软限位采样 TCP…':'';
    send('reach:'+(on?'on:'+$('robotList').value:'off'));
};
