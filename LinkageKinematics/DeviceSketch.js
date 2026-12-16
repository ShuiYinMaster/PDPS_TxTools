"use strict";
const DeviceSketch = (() => {
// Compile only the numeric subset of PS formulas. Angles stay in radians.
function compileFormula(source, names) {
    const fns = Kinematics.formulaFunctions;
    const raw = String(source||"").match(/[TD]\s*\([^()]+\)|(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?|[a-z_]\w*|>=|<=|==|!=|\S/gi)||[];
    // PS permits adjacent factors. D(...) and T(...) each occupy one token.
    // Insert multiplication before parsing precedence, without joining malformed numbers.
    const tokens=[];
    const numeric=t=>t!=null && /^[\d.]/.test(t);
    for(const token of raw) {
        const previous=tokens.at(-1);
        const closed=previous?.endsWith(")");
        if((closed || numeric(previous)) && (token==="(" || /^[a-z_]/i.test(token) || (closed && numeric(token))))
            tokens.push("*");
        tokens.push(token);
    }
    let i=0;
    const take=t=>tokens[i]===t && (++i>0);
    function end() {
        if(!take(")")) throw Error(i===tokens.length?"公式缺少右括号":"右括号前出现意外内容 "+tokens[i]);
    }
    function atom() {
        if(take("-")) {const a=atom();return get=>-a(get);}
        if(take("+")) return atom();
        if(take("(")) {const a=expression();end();return a;}
        const token=tokens[i++];
        if(Number.isFinite(Number(token))) return ()=>Number(token);
        const ref=/^([TD])\s*\(([^()]+)\)$/i.exec(token);
        if(ref) {
            const joint=names.get(ref[2].trim());
            if(!joint || joint.type!==(ref[1].toUpperCase()==="T"?"Revolute":"Prismatic"))
                throw Error("引用无效或重名 "+token);
            return get=>get(joint);
        }
        const name=String(token).toLowerCase();
        if(!Object.hasOwn(fns,name)||!take("(")) throw Error("不支持的公式项 "+token);
        const fn=fns[name], args=[];
        for(let k=0;k<fn.length;k++) {
            if((k && !take(",")) || i>=tokens.length || tokens[i]===")" || tokens[i]===",")
                throw Error(name+" 需要 "+fn.length+" 个参数");
            args.push(expression());
        }
        if(tokens[i]===",") throw Error(name+" 需要 "+fn.length+" 个参数");
        end();
        return get=>fn(...args.map(arg=>arg(get)));
    }
    const ops={"+":(a,b)=>a+b,"-":(a,b)=>a-b,"*":(a,b)=>a*b,"/":(a,b)=>a/b,
        ">":(a,b)=>+(a>b),"<":(a,b)=>+(a<b),">=":(a,b)=>+(a>=b),"<=":(a,b)=>+(a<=b),
        "==":(a,b)=>+(a===b),"!=":(a,b)=>+(a!==b)};
    function expression(min=1) {
        let left=atom();
        while(i<tokens.length) {
            const op=tokens[i];
            if(!Object.hasOwn(ops,op)) break;
            const priority=["*","/"].includes(op)?3:["+","-"].includes(op)?2:1;
            if(priority<min) break;
            i++;
            const a=left,b=expression(priority+1);
            left=get=>ops[op](a(get),b(get));
        }
        return left;
    }
    const result=expression();
    if(i!==tokens.length) throw Error("公式有未识别内容 "+tokens[i]);
    return result;
}

function createMotion(joints,before,axisOK) {
    const names=new Map(), order=[], visited=new Set(), pending=new Set();
    for(const j of joints) names.set(j.name,names.has(j.name)?null:j);
    function visit(j) {
        if(visited.has(j)) return;
        if(pending.has(j)||before(j).length>1) throw Error("闭环或多父级连接需用 PS 求解");
        pending.add(j);
        before(j).forEach(visit);
        pending.delete(j); visited.add(j);order.push(j);
    }
    for(const j of joints) {
        visit(j);
        if(!j.drive) {
            try { j.compute=compileFormula(j.formula,names); }
            catch(e) {throw Error(j.name+" · "+e.message);}
        }
        j.input=j.value??0;
    }
    function solve() {
        const values=new Map(), busy=new Set();
        function get(j) {
            if(values.has(j)) return values.get(j);
            if(busy.has(j)) throw Error(j.name+" · 公式循环引用");
            busy.add(j);
            const v=j.drive?j.input:j.compute(get);
            if(!Number.isFinite(v)) throw Error(j.name+" · 超出公式定义域");
            busy.delete(j);values.set(j,v);return v;
        }
        joints.forEach(get);
        return values;
    }
    const initial=solve();
    for(const [j,v] of initial) {
        if(j.value!=null && !joints.some(item=>item.edited) && Math.abs(v-j.value)>1e-5*Math.max(1,Math.abs(v)))
            throw Error(j.name+" · 公式初值与 PS 不一致");
        j.start=j.now=v;
    }
    // Transform each reference axis by all upstream rotations and translations.
    // Each frame stores the images of the three basis vectors and the origin.
    const identity=[[1,0,0],[0,1,0],[0,0,1],[0,0,0]];
    const plus=(a,b)=>a.map((v,i)=>v+b[i]);
    const diff=(a,b)=>a.map((v,i)=>v-b[i]);
    const mul=(a,k)=>a.map(v=>v*k);
    function mapPoint(m,p) {
        return m[3].map((v,i)=>v+p[0]*m[0][i]+p[1]*m[1][i]+p[2]*m[2][i]);
    }
    function update() {
        const values=solve();
        for(const j of order) {
            const delta=values.get(j)-j.start;
            const m=before(j)[0]?.frame || identity;
            if(!axisOK(j)) {
                j.frame=m;continue;
            }
            const a=mapPoint(m,j.axis), b=mapPoint(m,j.axis.slice(3)), vector=diff(b,a);
            const length=Math.hypot(...vector);
            if(length<1e-9) throw Error(j.name+" · 轴向长度为零");
            const u=mul(vector,1/length);
            j.anchor=a;
            if(j.type==="Prismatic") {
                const shift=mul(u,delta);
                j.frame=[m[0],m[1],m[2],plus(m[3],shift)];
                j.moved=[...plus(a,shift),...plus(b,shift)];
            } else {
                if(j.type!=="Revolute" && delta!==0) throw Error(j.name+" · 不支持此关节类型");
                const [x,y,z]=u,c=Math.cos(delta),s=Math.sin(delta);
                function rotate(v) {
                    const [p,q,r]=v, cross=[y*r-z*q,z*p-x*r,x*q-y*p];
                    return plus(plus(mul(v,c),mul(cross,s)),mul(u,(x*p+y*q+z*r)*(1-c)));
                }
                j.frame=[rotate(m[0]),rotate(m[1]),rotate(m[2]),plus(a,rotate(diff(m[3],a)))];
                j.moved=[...a,...b];
            }
        }
        for(const [j,v] of values) j.now=v;
    }
    update();
    return update;
}


const validAxis=j=>Array.isArray(j.axis)&&j.axis.length===6&&j.axis.every(Number.isFinite);
const unit=j=>j.type==="Revolute"?180/Math.PI:1;
function graph(joints) {
    const incoming=new Map(),outgoing=new Map();
    function add(map,key,j) {
        if(key==null) return;
        if(!map.has(key)) map.set(key,[]);
        map.get(key).push(j);
    }
    for(const j of joints) {add(incoming,j.child,j);add(outgoing,j.parent,j);}
    return {before:j=>incoming.get(j.parent)||[],after:j=>outgoing.get(j.child)||[]};
}

// Each joint is a sketch node. A branching Link has multiple segments sharing its pivot.
// A terminal Link gets a handle so its rotation remains visible and selectable.
function convert(data) {
    const {links,joints}=data;
    if(!joints.length) throw Error("设备没有可载入的关节。");
    const {before,after}=graph(joints);
    const names=new Map(links.map(l=>[l.id,l.name]));
    const nodes=[],members=[],seen=new Set();
    let row=0;
    function node(name,x,y,type) {
        const n={name,id:"N"+(nodes.length+1),x,y,type,axis:0,side:0};
        nodes.push(n);return n;
    }
    function visit(j,depth) {
        if(seen.has(j)) return;
        seen.add(j);
        const children=after(j).map(c=>visit(c,depth+1)).filter(Boolean);
        const y=children.length?(children[0].y+children.at(-1).y)/2:-(row++)*80;
        const n=node(j.name||"J"+seen.size,depth*125,y,before(j).length?"free":"fixed");
        j.node=n.id;
        return n;
    }
    joints.filter(j=>!before(j).length).forEach(j=>visit(j,0));
    joints.forEach(j=>visit(j,0));
    const offline=joints.every(j=>j.value==null);
    for(const [i,j] of joints.entries()) {
        j.originalFormula=j.formula;
        const a=nodes.find(n=>n.id===j.node);
        const ends=after(j).filter(c=>c!==j).map(c=>c.node);
        const name=names.get(j.child)||"Link "+(i+1);
        if(!ends.length) ends.push(node(name+" 端",a.x+90,a.y,"free").id);
        const k=unit(j),span=k===1?50:30;
        const low=offline?-span:(j.low-j.value)*k, high=offline?span:(j.high-j.value)*k;
        const active=j.drive && j.enabled!==false && ["Revolute","Prismatic"].includes(j.type) &&
            Number.isFinite(low)&&Number.isFinite(high)&&low<=0&&high>=0&&low<high;
        for(const [index,b] of ends.entries()) {
            const id="L"+(members.length+1),drive=active&&!index;
            if(!index) j.member=id;
            members.push({id,name:index?name+" · "+(index+1):name,a:a.id,b,
                type:drive?(k===1?"linear":"rotary"):"rigid",driver:drive?j.name:"drive_"+id,
                gain:1,value:0,low:drive?low:-30,high:drive?high:30,length:1,angle:0,ref:"",
                color:memberColors[i%memberColors.length]});
        }
    }
    return {nodes,members,outputs:[],mechanism:{links,joints,offline}};
}

function signature(model) {
    return JSON.stringify([model.nodes.map(n=>[n.id,n.type]),model.members.map(m=>
        [m.id,m.type,m.a,m.b,m.third,m.ref||"",m.driver])]);
}
function changes(model) {
    const members=new Map(model.members.map(m=>[m.id,m]));
    const edits=[];
    for(const j of model.mechanism.joints) {
        const m=members.get(j.member);
        if(!j.drive && j.edited) edits.push({id:j.id,formula:j.formula});
        if(!j.drive || !Number.isFinite(j.value)) continue;
        if(!isDrive(m)) {
            if(j.pendingLimits) edits.push(j.pendingLimits);
            continue;
        }
        const k=unit(j),low=m.low+j.value*k,high=m.high+j.value*k;
        if(j.pendingLimits?.min!=null || Math.abs(low-j.low*k)>1e-7 || Math.abs(high-j.high*k)>1e-7)
            edits.push({...j.pendingLimits,id:j.id,low,high});
    }
    return edits;
}
function stage(model,changes) {
    const edits=new Map(changes.map(edit=>[edit.id,edit]));
    const members=new Map(model.members.map(m=>[m.id,m]));
    for(const j of model.mechanism.joints) {
        const edit=edits.get(j.id),m=members.get(j.member);
        if(!j.drive) {
            j.formula=edit?.formula ?? j.originalFormula;
            j.edited=j.formula!==j.originalFormula;
        } else {
            j.pendingLimits=edit;
            if(!isDrive(m)) continue;
            const k=unit(j);
            m.low=edit?edit.low-j.value*k:(j.low-j.value)*k;
            m.high=edit?edit.high-j.value*k:(j.high-j.value)*k;
            if(m.value<m.low || m.value>m.high) m.value=0;
        }
    }
}
function remap(model,source,nodeIds,memberIds) {
    if(!source) return;
    if(!Array.isArray(source.joints)||!Array.isArray(source.links)) throw Error("设备运动学数据不完整。");
    for(const j of source.joints) {
        j.node=nodeIds.get(j.node);j.member=memberIds.get(j.member);
        if(!j.node||!j.member||typeof j.name!=="string") throw Error("设备关节与草图不匹配。");
    }
    model.mechanism=source;
}

function solve(model,frames) {
    const {links,offline}=model.mechanism;
    const joints=model.mechanism.joints.map(j=>({...j}));
    const {before,after}=graph(joints);
    const nodes=new Map(model.nodes.map(n=>[n.id,n])), members=new Map(model.members.map(m=>[m.id,m]));
    for(const j of joints) {
        const point=frames["point:"+j.node]?.point;
        if(point && validAxis(j)) j.axis=j.axis.map((v,i)=>v+point[i%3]-j.axis[i%3]);
    }
    const spatial=!offline && joints.every(validAxis);
    // Never mix spatial and schematic coordinates within one chain.
    const update=createMotion(joints,before,spatial?validAxis:()=>false);
    const project=([x,y,z])=>({x:.8660254*(x-y),y:z-.5*(x+y)});
    const lengths={};
    function sampleDrives(changes={}) {
        try {
            for(const j of joints) {
                const m=members.get(j.member);
                if(j.drive && isDrive(m)) j.input=j.start+(Object.hasOwn(changes,m.driver)?changes[m.driver]:m.value/unit(j))*m.gain;
            }
            update();
            const positions=Object.fromEntries(model.nodes.map(n=>[n.id,{x:n.x,y:n.y}]));
            const done=new Set();
            function place(j) {
                if(done.has(j)) return;
                const p=before(j)[0];
                if(p) place(p);
                done.add(j);
                const n=nodes.get(j.node),m=members.get(j.member);
                let a;
                if(spatial) a=project(j.anchor);
                else if(!p) a={x:n.x,y:n.y};
                else a=p.end(n);
                positions[n.id]=a;
                if(spatial) {
                    const r=j.frame[0],s=j.frame[1],t=j.frame[2];
                    const direction=j.axis.slice(0,3).map((v,i)=>j.axis[i+3]-v);
                    const d=Math.hypot(...direction);
                    const axis=direction.map(v=>v/d);
                    const u=j.type==="Prismatic"?axis:Math.abs(axis[0])<.8?[1,0,0]:[0,1,0];
                    j.end=()=>project(j.moved.slice(0,3).map((v,i)=>v+35*(r[i]*u[0]+s[i]*u[1]+t[i]*u[2])));
                } else {
                    const delta=j.now-j.start;
                    j.angle=(p?.angle||0)+(j.type==="Revolute"?delta:0);
                    const c=Math.cos(j.angle),s=Math.sin(j.angle);
                    j.end=b=>{
                        const dx=b.x-n.x+(j.type==="Prismatic"?delta:0),dy=b.y-n.y;
                        return {x:a.x+c*dx-s*dy,y:a.y+s*dx+c*dy};
                    };
                }
                if(!after(j).length) positions[m.b]=j.end(nodes.get(m.b));
            }
            joints.forEach(place);
            return {positions,problems:[],warnings:[],values:Object.fromEntries(joints.map(j=>[j.node,j.now*unit(j)]))};
        } catch(e) {return {problems:[e.message],warnings:[]};}
    }
    const reference=sampleDrives(Object.fromEntries(model.members.filter(isDrive).map(m=>[m.driver,0])));
    if(reference.problems.length) throw Error(reference.problems[0]);
    for(const m of model.members) lengths[m.id]=distance(reference.positions[m.a],reference.positions[m.b]);
    const current=sampleDrives();
    const plan={links,joints:joints.map(j=>({...j,type:j.type==="Revolute"?"R":"P",limits:[j.low,j.high]})),
        formulas:joints.filter(j=>!j.drive).map(j=>({name:j.name,formula:j.formula}))};
    function validateLimits() {
        if(current.problems.length) throw Error(current.problems[0]);
        const changed=changes(model);
        for(const change of changed) {
            if(change.low==null) continue;
            const j=joints.find(item=>item.id===change.id);
            const m=members.get(j.member);
            const value=j.value*unit(j);
            if(!Number.isFinite(change.low)||!Number.isFinite(change.high)||change.low>=change.high||
                change.low>value||change.high<value)
                throw Error(j.name+" 的限位须包含载入位置。");
            if(!isDrive(m)) continue;
            for(const v of [m.low,m.high]) {
                const error=sampleDrives({[m.driver]:v/unit(j)}).problems[0];
                if(error) throw Error(j.name+" 限位不可达 · "+error);
            }
        }
    }
    return {result:{reference,current,sampleDrives,travelLimits:[]},lengths,plan,spatial,validateLimits,
        plane:{offsets:{}},measurements:new Map()};
}
// Run exported formulas through the actual device reader before PS creates any links.
function verifyPlan(plan) {
    const formulas=new Map(plan.formulas.map(f=>[f.name,f.formula]));
    const joints=plan.joints.map(j=>({
        name:j.name, type:j.type==="R"?"Revolute":"Prismatic",
        drive:j.limits!=null, value:0, formula:formulas.get(j.name)
    }));
    try {
        createMotion(joints,()=>[],()=>false);
    } catch(e) {
        throw Error("生成公式回读失败 · "+e.message);
    }
}
return {convert,remap,solve,signature,changes,stage,verifyPlan};
})();
