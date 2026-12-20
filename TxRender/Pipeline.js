// Offscreen geometry pass -> depth/normal lighting and edges -> FXAA / supersample resolve.
const renderer = {};
function linkPass(vs,fs) {
    const p=gl.createProgram();
    for(const [type,source] of [[gl.VERTEX_SHADER,vs],[gl.FRAGMENT_SHADER,fs]]) {
        const s=gl.createShader(type);
        gl.shaderSource(s,source); gl.compileShader(s);
        if(!gl.getShaderParameter(s,gl.COMPILE_STATUS)) throw Error(gl.getShaderInfoLog(s));
        gl.attachShader(p,s); gl.deleteShader(s);
    }
    gl.linkProgram(p);
    if(!gl.getProgramParameter(p,gl.LINK_STATUS)) throw Error(gl.getProgramInfoLog(p));
    return p;
}
function bindMap(p,name,tex,unit) {
    gl.activeTexture(gl.TEXTURE0+unit);
    gl.bindTexture(gl.TEXTURE_2D,tex);
    gl.uniform1i(gl.getUniformLocation(p,name),unit);
}
function initPipeline() {
    const full=`#version 300 es
    out vec2 uv;
    void main() {
        uv=vec2(float((gl_VertexID<<1)&2),float(gl_VertexID&2));
        gl_Position=vec4(uv*2.-1.,0.,1.);
    }`;
    // Orthographic shadow map aligned with the same key light as the material shader.
    renderer.sun=linkPass(`#version 300 es
        layout(location=0) in vec3 position;
        uniform mat3 rotation, sunCamera;
        uniform vec3 offset, projection;
        void main(){gl_Position=vec4((sunCamera*(rotation*position+offset))*projection,1.);}`,
        `#version 300 es
        precision highp float;
        void main(){}`);
    renderer.shadowTarget=gl.createFramebuffer();
    gl.bindFramebuffer(gl.FRAMEBUFFER,renderer.shadowTarget);
    renderer.shadowMap=gl.createTexture();
    gl.activeTexture(gl.TEXTURE4);
    gl.bindTexture(gl.TEXTURE_2D,renderer.shadowMap);
    gl.texStorage2D(gl.TEXTURE_2D,1,gl.DEPTH_COMPONENT24,2048,2048);
    for(const k of [gl.TEXTURE_MIN_FILTER,gl.TEXTURE_MAG_FILTER])gl.texParameteri(gl.TEXTURE_2D,k,gl.NEAREST);
    for(const k of [gl.TEXTURE_WRAP_S,gl.TEXTURE_WRAP_T])gl.texParameteri(gl.TEXTURE_2D,k,gl.CLAMP_TO_EDGE);
    gl.framebufferTexture2D(gl.FRAMEBUFFER,gl.DEPTH_ATTACHMENT,gl.TEXTURE_2D,renderer.shadowMap,0);
    gl.drawBuffers([gl.NONE]);gl.readBuffer(gl.NONE);
    renderer.shadowReady=gl.checkFramebufferStatus(gl.FRAMEBUFFER)===gl.FRAMEBUFFER_COMPLETE;
    if(!renderer.shadowReady){$('shadow').checked=false;$('shadow').disabled=true;}
    gl.activeTexture(gl.TEXTURE0);
    gl.bindFramebuffer(gl.FRAMEBUFFER,null);
    renderer.light=linkPass(full,`#version 300 es
    precision highp float;
    precision highp int;
    in vec2 uv;
    uniform highp sampler2D depthMap, surface, paint, sunDepth;
    uniform mat3 lightBasis;
    uniform float lightSize;
    uniform vec2 px;
    uniform float depthPixels, density;
    uniform bool ao, shadow, contours;
    uniform int selection;
    out vec4 result;
    int owner(vec4 s){ return int(round(s.b*255.))+256*int(round(s.a*255.)); }
    float delta(vec2 at,float z){return (z-texture(depthMap,at).r)*depthPixels;}
    void main(){
        vec4 s=texture(surface,uv);
        int id=owner(s);
        vec3 base=texture(paint,uv).rgb;
        float z=texture(depthMap,uv).r;
        vec2 xy=s.xy*2.-1.;
        vec3 normal=vec3(xy,sqrt(max(0.,1.-dot(xy,xy))));
        bool edge=false,outline=false;
        if(contours || selection!=0){
            for(int i=0;i<4;i++){
                vec2 axis=i<2?vec2(1,0):vec2(0,1);
                vec2 stepUV=px*axis*((i%2==0)?1.:-1.)*density;
                int other=owner(texture(surface,uv+stepUV));
                if(other!=id) edge=true;
                if(selection!=0 && ((id==selection)!=(owner(texture(surface,uv+stepUV*1.7))==selection))) outline=true;
            }
        }
        if(id==0) {
            result=vec4(outline?vec3(.14,.96,.91):mix(vec3(.067,.103,.149),vec3(.19,.265,.33),uv.y),1.);
            return;
        }
        float attenuation=1.;
        float phase=fract(52.982*fract(dot(floor(gl_FragCoord.xy),vec2(.06711,.005837))));
        if(ao){
            // Orthographic depth in screen pixels, cosine weighted hemisphere above the actual face.
            float sum=0.;
            for(int i=0;i<16;i++){
                float t=(float(i)+.5)/16.;
                float angle=float(i)*2.399963+phase*1.4;
                vec2 d=round(vec2(cos(angle),sin(angle))*(2.+t*t*34.)*density);
                vec3 v=vec3(d,delta(uv+d*px,z));
                float len=length(v);
                sum+=max(0.,dot(normal,v)/len-.068)*(1.-smoothstep(3.,48.,len/density));
            }
            attenuation*=1.-min(.53,sum*.107);
        }
        if(shadow){
            vec3 q=lightBasis*vec3((uv-.5)/px,(.5-z)*depthPixels);
            vec3 n=lightBasis*normal;
            vec2 st=q.xy/lightSize+.5;
            float texel=lightSize/2048.;
            if(n.z>.05 && all(greaterThan(st,vec2(.01))) && all(lessThan(st,vec2(.99)))){
                float bias=texel*(.55+.6/max(n.z,.14));
                float blocker=0., weight=0.;
                for(int i=0;i<9;i++){
                    float a=float(i)*2.4;
                    vec2 d=vec2(cos(a),sin(a))*float(i)*.61*texel;
                    float gap=(.5-texture(sunDepth,st+d/lightSize).r)*depthPixels-q.z+dot(n.xy,d)/n.z;
                    if(gap>bias){blocker+=gap; weight++;}
                }
                float penumbra=clamp(blocker/max(1.,weight)*.085,texel*1.45,10.*density);
                float obscured=0.;
                for(int i=0;i<20;i++){
                    float a=float(i)*2.399963+phase*.55;
                    vec2 d=vec2(cos(a),sin(a))*sqrt((float(i)+.5)/20.)*penumbra;
                    float gap=(.5-texture(sunDepth,st+d/lightSize).r)*depthPixels-q.z+dot(n.xy,d)/n.z;
                    obscured+=smoothstep(bias,bias+texel,gap);
                }
                attenuation*=1.-.37*obscured/20.*smoothstep(.05,.52,n.z);
            }
        }
        // Keep inspection colours independent of lighting.
        if(texture(paint,uv).a>.75) base*=attenuation;
        if(contours && edge) base*=.56;
        if(outline) base=vec3(.14,.96,.91);
        result=vec4(base,1.);
    }`);
    renderer.resolve=linkPass(full,`#version 300 es
    precision highp float;
    in vec2 uv;
    uniform highp sampler2D imageMap;
    uniform vec2 px;
    uniform bool fxaa;
    out vec4 result;
    vec3 tap(vec2 p){return texture(imageMap,uv+p*px).rgb;}
    float luma(vec3 c){return dot(c,vec3(.299,.587,.114));}
    void main(){
        vec3 c=tap(vec2(0));
        if(fxaa){
            float nw=luma(tap(vec2(-1,1))), ne=luma(tap(vec2(1,1)));
            float sw=luma(tap(vec2(-1,-1))), se=luma(tap(vec2(1,-1)));
            float hi=max(luma(c),max(max(nw,ne),max(sw,se)));
            float lo=min(luma(c),min(min(nw,ne),min(sw,se)));
            if(hi-lo>max(.035,hi*.09)){
                vec2 dir=vec2(-(nw+ne-sw-se),nw+sw-ne-se);
                dir=clamp(dir/(min(abs(dir.x),abs(dir.y))+max(.008,(nw+ne+sw+se)*.03125)),vec2(-6),vec2(6));
                vec3 a=(tap(dir/6.)+tap(-dir/6.))*.5;
                vec3 b=a*.5+(tap(dir*.5)+tap(-dir*.5))*.25;
                c=mix(c,(luma(b)<lo || luma(b)>hi)?a:b,.86);
            }
        }
        result=vec4(c,1.);
    }`);
    renderer.geometry=gl.createFramebuffer();
    renderer.lighting=gl.createFramebuffer();
    renderer.blank=gl.createVertexArray();
    renderer.lodBuffer=gl.createBuffer();
    initParticles();
}
function targetSize(w,h) {
    const r=renderer;
    if(r.w===w && r.h===h) return;
    gl.activeTexture(gl.TEXTURE1);
    function attachment(name,slot,depth=false) {
        if(r[name]) gl.deleteTexture(r[name]);
        const t=r[name]=gl.createTexture();
        gl.bindTexture(gl.TEXTURE_2D,t);
        gl.texStorage2D(gl.TEXTURE_2D,1,depth?gl.DEPTH_COMPONENT24:gl.RGBA8,w,h);
        const filter=name==='lit'?gl.LINEAR:gl.NEAREST;
        gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MIN_FILTER,filter);
        gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MAG_FILTER,filter);
        gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_S,gl.CLAMP_TO_EDGE);
        gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_T,gl.CLAMP_TO_EDGE);
        gl.framebufferTexture2D(gl.FRAMEBUFFER,slot,gl.TEXTURE_2D,t,0);
    }
    function check(){
        if(gl.checkFramebufferStatus(gl.FRAMEBUFFER)!==gl.FRAMEBUFFER_COMPLETE)
            throw Error('无法分配渲染缓冲区，请降低抗锯齿倍率或缩小窗口。');
    }
    gl.bindFramebuffer(gl.FRAMEBUFFER,r.geometry);
    attachment('paint',gl.COLOR_ATTACHMENT0);
    attachment('surface',gl.COLOR_ATTACHMENT1);
    attachment('depth',gl.DEPTH_ATTACHMENT,true);
    gl.drawBuffers([gl.COLOR_ATTACHMENT0,gl.COLOR_ATTACHMENT1]);
    check();
    gl.bindFramebuffer(gl.FRAMEBUFFER,r.lighting);
    attachment('lit',gl.COLOR_ATTACHMENT0);
    check();
    r.w=w; r.h=h;
    gl.activeTexture(gl.TEXTURE0);
}
function castShadows(unit,selectedIndex,automatic) {
    const r=renderer;
    r.cast=$('shadow').checked && !isolated && r.shadowReady;
    if(!r.cast)return;
    const normalize=v=>scale(v,1/Math.hypot(...v));
    const z=normalize([-.68,.48,.58]),x=normalize([z[2],0,-z[0]]);
    const y=[z[1]*x[2],z[2]*x[0]-z[0]*x[2],-z[1]*x[0]];
    r.lightBasis=[x[0],y[0],z[0],x[1],y[1],z[1],x[2],y[2],z[2]];
    const b=basis(), camera=[];
    for(let i=0;i<3;i++){
        const col=[b[0][i],b[1][i],b[2][i]];
        camera.push(dot(x,col),dot(y,col),dot(z,col));
    }
    const p=r.sun, pair=frame.pairs[focusIndex];
    // unit is twice the orthographic pixels/mm. Shadow span is in mm, filter distances in pixels.
    const span=2.35*Math.hypot(r.w,r.h)/unit;
    r.lightSize=span*unit*.5;
    gl.useProgram(p);
    gl.bindFramebuffer(gl.FRAMEBUFFER,r.shadowTarget);
    gl.viewport(0,0,2048,2048);
    gl.clear(gl.DEPTH_BUFFER_BIT);
    gl.uniformMatrix3fv(gl.getUniformLocation(p,'sunCamera'),false,camera);
    gl.uniform3f(gl.getUniformLocation(p,'projection'),2/span,2/span,-1/(8*radius));
    const rot=gl.getUniformLocation(p,'rotation'), pos=gl.getUniformLocation(p,'offset');
    let coarse=null;
    scene.meshes.forEach((mesh,i)=>{
        if(pair && pair.a!==i && pair.b!==i)return;
        const m=frame.transforms[i];
        const simplify=!!(automatic && mesh.lod && selectedIndex!==i && !mesh.hit && mesh.span*unit*.5<56);
        if(coarse!==simplify){
            coarse=simplify;
            gl.bindBuffer(gl.ARRAY_BUFFER,coarse?r.lodBuffer:buffer);
            gl.vertexAttribPointer(0,3,gl.FLOAT,false,0,0);
        }
        gl.uniformMatrix3fv(rot,false,m.slice(0,9));
        gl.uniform3fv(pos,sub(m.slice(9),center));
        if(coarse)gl.drawArrays(gl.TRIANGLES,mesh.lod.start,mesh.lod.count);
        else gl.drawArrays(gl.TRIANGLES,mesh.first*3,mesh.count*3);
    });
    gl.useProgram(program);
    gl.bindFramebuffer(gl.FRAMEBUFFER,r.geometry);
    gl.viewport(0,0,r.w,r.h);
}
function compose(w,h,density,selectedIndex,unit) {
    const r=renderer;
    gl.disable(gl.DEPTH_TEST);
    gl.bindVertexArray(r.blank);
    gl.bindFramebuffer(gl.FRAMEBUFFER,r.lighting);
    const p=r.light;
    gl.useProgram(p);
    bindMap(p,'paint',r.paint,1); bindMap(p,'surface',r.surface,2); bindMap(p,'depthMap',r.depth,3);
    bindMap(p,'sunDepth',r.shadowReady?r.shadowMap:r.depth,4);
    gl.uniform1i(gl.getUniformLocation(p,'shadow'),r.cast?1:0);
    if(r.cast){
        gl.uniformMatrix3fv(gl.getUniformLocation(p,'lightBasis'),false,r.lightBasis);
        gl.uniform1f(gl.getUniformLocation(p,'lightSize'),r.lightSize);
    }
    for(const k of ['ao','contours']) gl.uniform1i(gl.getUniformLocation(p,k),$(k).checked);
    gl.uniform1i(gl.getUniformLocation(p,'selection'),selectedIndex+1);
    gl.uniform2f(gl.getUniformLocation(p,'px'),1/r.w,1/r.h);
    gl.uniform1f(gl.getUniformLocation(p,'density'),density);
    gl.uniform1f(gl.getUniformLocation(p,'depthPixels'),8*radius*unit);
    gl.drawArrays(gl.TRIANGLES,0,3);
    renderParticles(unit);
    gl.bindFramebuffer(gl.FRAMEBUFFER,null);
    gl.viewport(0,0,w,h);
    gl.useProgram(r.resolve);
    bindMap(r.resolve,'imageMap',r.lit,1);
    gl.uniform2f(gl.getUniformLocation(r.resolve,'px'),1/r.w,1/r.h);
    gl.uniform1i(gl.getUniformLocation(r.resolve,'fxaa'),$('aa').value!=='off');
    gl.drawArrays(gl.TRIANGLES,0,3);
    gl.activeTexture(gl.TEXTURE0);
    gl.bindVertexArray(null);
    gl.enable(gl.DEPTH_TEST);
    gl.useProgram(program);
    gl.bindBuffer(gl.ARRAY_BUFFER,buffer);
}

// Vertex clustering in each rigid body's own coordinate system. Full-resolution IDs never change.
function buildLod() {
    const use=scene.count>90000;
    const chunks=[];
    let offset=0;
    for(const mesh of scene.meshes){
        const start=mesh.first*9, end=start+mesh.count*9;
        const lo=[Infinity,Infinity,Infinity], hi=lo.map(x=>-x);
        for(let j=start;j<end;j+=3) for(let k=0;k<3;k++){
            lo[k]=Math.min(lo[k],positions[j+k]); hi[k]=Math.max(hi[k],positions[j+k]);
        }
        mesh.mid=scale(add(lo,hi),.5);
        mesh.span=Math.hypot(...sub(hi,lo));
        mesh.lod=null;
        if(!use || mesh.count<256 || mesh.span<1e-6) continue;
        const factor=32/mesh.span;
        const cells=new Map(), temp=new Float32Array(end-start);
        let n=0;
        function cluster(j){
            const id=Math.floor((positions[j]-lo[0])*factor)+
                64*Math.floor((positions[j+1]-lo[1])*factor)+4096*Math.floor((positions[j+2]-lo[2])*factor);
            if(!cells.has(id)) cells.set(id,j);
            return cells.get(id);
        }
        for(let j=start;j<end;j+=9){
            const a=cluster(j),b=cluster(j+3),c=cluster(j+6);
            if(a===b||a===c||b===c) continue;
            for(const v of [a,b,c]){ temp[n++]=positions[v]; temp[n++]=positions[v+1]; temp[n++]=positions[v+2]; }
        }
        if(n<9 || n>temp.length*.76) continue;
        mesh.lod={start:offset/3,count:n/3};
        chunks.push(temp.slice(0,n)); offset+=n;
    }
    gl.bindBuffer(gl.ARRAY_BUFFER,renderer.lodBuffer);
    gl.bufferData(gl.ARRAY_BUFFER,offset*4,gl.STATIC_DRAW);
    let at=0;
    for(const chunk of chunks){gl.bufferSubData(gl.ARRAY_BUFFER,at,chunk); at+=chunk.byteLength;}
    gl.bindBuffer(gl.ARRAY_BUFFER,buffer);
}
function useGeometry(coarse) {
    gl.bindBuffer(gl.ARRAY_BUFFER,coarse?renderer.lodBuffer:buffer);
    gl.vertexAttribPointer(0,3,gl.FLOAT,false,0,0);
    gl.uniform1i(uniforms.coarse,coarse);
}
