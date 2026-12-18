// One reusable context. Mesh layout matches PreviewMesh.Write (little-endian).
class LibraryViewer {
    constructor(canvas) {
        this.canvas = canvas;
        const gl = this.gl = canvas.getContext('webgl2', {antialias:true, alpha:true});
        if (!gl) throw Error('无法启用 WebGL 2，请检查显卡或切换到图片。');
        const program = this.program = gl.createProgram();
        const shader = (type, source) => {
            const s = gl.createShader(type);
            gl.shaderSource(s, '#version 300 es\n' + source);
            gl.compileShader(s);
            if (!gl.getShaderParameter(s, gl.COMPILE_STATUS)) throw Error(gl.getShaderInfoLog(s));
            gl.attachShader(program,s);
            gl.deleteShader(s);
        };
        shader(gl.VERTEX_SHADER, `
            in vec3 pos, rgb;
            uniform vec3 center;
            uniform vec2 scale, offset, angles;
            uniform float radius;
            out vec3 v, color;
            void main(){
                vec3 p=(pos-center)/radius;
                vec2 c=cos(angles), s=sin(angles);
                float depth = s.x*p.x - c.x*p.y;
                v=vec3(c.x*p.x+s.x*p.y, c.y*p.z-s.y*depth, s.y*p.z+c.y*depth);
                gl_Position=vec4(v.xy*scale+offset, -v.z*.5, 1.);
                color=rgb;
            }`);
        shader(gl.FRAGMENT_SHADER, `
            precision highp float;
            in vec3 v, color;
            out vec4 pixel;
            void main(){
                vec3 n=normalize(cross(dFdx(v),dFdy(v)));
                vec3 light=normalize(vec3(-.4,.7,.66));
                float diffuse=.51+.44*max(dot(n,light),0.)+.08*n.z;
                float gloss=.20*pow(max(dot(n,normalize(light+vec3(0,0,1))),0.),26.);
                pixel=vec4(color*diffuse+gloss+.018,1.);
            }`);
        gl.linkProgram(program);
        if (!gl.getProgramParameter(program,gl.LINK_STATUS)) throw Error(gl.getProgramInfoLog(program));
        gl.useProgram(program);
        gl.enable(gl.DEPTH_TEST);
        gl.bindBuffer(gl.ARRAY_BUFFER,gl.createBuffer());
        for(const [name,type,offset] of [['pos',gl.FLOAT,0],['rgb',gl.UNSIGNED_BYTE,12]]) {
            const loc=gl.getAttribLocation(program,name);
            gl.enableVertexAttribArray(loc);
            gl.vertexAttribPointer(loc,3,type,type!==gl.FLOAT,16,offset);
        }
        this.uniform = Object.fromEntries(['scale','offset','angles','center','radius'].map(k=>[k,gl.getUniformLocation(program,k)]));
        this.resize = new ResizeObserver(()=>this.draw());
        this.resize.observe(canvas);
        canvas.oncontextmenu=e=>e.preventDefault();
        canvas.onpointerdown=e=>{
            canvas.setPointerCapture(e.pointerId);
            this.drag={id:e.pointerId, x:e.clientX, y:e.clientY, pan:this.pan || e.button!==0};
        };
        canvas.onlostpointercapture=()=>this.drag=null;
        canvas.onpointermove=e=>{
            const d=this.drag;
            if(!d || e.pointerId!==d.id) return;
            const dx=e.clientX-d.x,dy=e.clientY-d.y;
            d.x=e.clientX;d.y=e.clientY;
            if(d.pan){this.x+=dx;this.y-=dy;}
            else {this.a+=dx*.012;this.b+=dy*.012;}
            this.draw();
        };
        canvas.addEventListener('wheel',e=>{
            if(e.shiftKey || !this.count) return;
            e.preventDefault();
            const rect=canvas.getBoundingClientRect();
            const units=e.deltaMode===1?16:e.deltaMode===2?rect.height:1;
            const delta=Math.max(-240,Math.min(240,e.deltaY*units));
            this.zoom(Math.exp(-.0015*delta),e.clientX-rect.left-rect.width/2,rect.height/2-e.clientY-19);
        },{passive:false});
        canvas.ondblclick=()=>this.reset();
    }
    clear(){
        this.count=0;
        this.gl.bufferData(this.gl.ARRAY_BUFFER,0,this.gl.STATIC_DRAW);
        this.gl.clear(this.gl.COLOR_BUFFER_BIT|this.gl.DEPTH_BUFFER_BIT);
    }
    load(bytes){
        if(bytes.byteLength<=4 || (bytes.byteLength-4)%48) throw Error('预览网格无效。');
        const p=new Float32Array(bytes,4), lo=[Infinity,Infinity,Infinity], hi=[-Infinity,-Infinity,-Infinity];
        for(let i=0;i<p.length;i+=4) for(let j=0;j<3;j++){
            lo[j]=Math.min(lo[j],p[i+j]); hi[j]=Math.max(hi[j],p[i+j]);
        }
        const size=hi.map((v,j)=>v-lo[j]), r=Math.hypot(...size)/2;
        if(!Number.isFinite(r)||!r) throw Error('模型尺寸无效。');
        const gl=this.gl;
        gl.bufferData(gl.ARRAY_BUFFER,new Uint8Array(bytes,4),gl.STATIC_DRAW);
        if(gl.getError()!==gl.NO_ERROR) throw Error('显存不足，无法加载此模型。');
        this.count=p.length/4;
        gl.uniform1f(this.uniform.radius,r);
        gl.uniform3fv(this.uniform.center,hi.map((v,j)=>(v+lo[j])/2));
        this.bounds=size.map(v=>v/(2*r));
        this.reset();
        return new DataView(bytes).getInt32(0,true);
    }
    reset(){this.drag=null;this.a=-.47;this.b=.32;this.x=this.y=0;this.factor=1;this.draw();}
    zoom(multiplier,px=0,py=0){
        const factor=Math.max(.08,Math.min(45,this.factor*multiplier));
        this.x=px+(this.x-px)*factor/this.factor;
        this.y=py+(this.y-py)*factor/this.factor;
        this.factor=factor;
        this.draw();
    }
    draw(){
        if(!this.count || this.frame) return;
        this.frame=requestAnimationFrame(()=>{
            this.frame=null;
            const gl=this.gl,c=this.canvas,u=this.uniform,w=c.clientWidth,h=c.clientHeight;
            if(!this.count||!w||!h) return;
            const dpi=Math.min(devicePixelRatio,2);
            if(c.width!==Math.round(w*dpi)||c.height!==Math.round(h*dpi)){
                c.width=Math.round(w*dpi);c.height=Math.round(h*dpi);
            }
            gl.viewport(0,0,c.width,c.height);
            gl.clear(gl.COLOR_BUFFER_BIT|gl.DEPTH_BUFFER_BIT);
            const [x,y,z]=this.bounds;
            // Project the full bounding box at the current angle, reserving space for the toolbar.
            const ca=Math.abs(Math.cos(this.a)),sa=Math.abs(Math.sin(this.a));
            const cb=Math.abs(Math.cos(this.b)),sb=Math.abs(Math.sin(this.b));
            const fit=Math.min(w*.91/(x*ca+y*sa),Math.max(1,h-78)*.94/(z*cb+sb*(x*sa+y*ca)));
            gl.uniform2f(u.angles,this.a,this.b);
            gl.uniform2f(u.scale,fit*this.factor/w,fit*this.factor/h);
            gl.uniform2f(u.offset,2*this.x/w,(2*this.y+38)/h);
            gl.drawArrays(gl.TRIANGLES,0,this.count);
        });
    }
}
