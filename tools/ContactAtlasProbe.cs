// Compile with .NET Framework csc /r:PresentationCore.dll /r:WindowsBase.dll and pass the built TxTools.dll path.
using System;
using System.IO;
using System.Linq;
using System.Collections;
using System.Reflection;
using System.Threading;
using System.Windows.Media.Media3D;

class ContactAtlasProbe
{
    const BindingFlags All = BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static;
    static Assembly plugin;
    static Type T(string type) {return plugin.GetType("TxTools.TxRender."+type,true);}
    static object Field(object value,string name) {return value.GetType().GetField(name,All).GetValue(value);}
    static void Set(object value,string name,object field) {value.GetType().GetField(name,All).SetValue(value,field);}
    static object New(Type type,params object[] args) {return Activator.CreateInstance(type,All,null,args,null);}
    static void Check(bool ok,string message) {if(!ok)throw new Exception(message);}
    static int Main(string[] args)
    {
        try { Run(args); return 0; }
        catch(Exception e) { Console.Error.WriteLine(e.GetBaseException().Message); return 1; }
    }
    static void Run(string[] args)
    {
        plugin=Assembly.Load(File.ReadAllBytes(args[0]));
        var panel=T("RenderPanel");
        var meshes=Array.CreateInstance(T("SurfaceMesh"),7);
        var bodies=Array.CreateInstance(T("PsScene+Body"),7);
        var tree=Array.CreateInstance(T("PsScene+Branch"),5);
        string[] names={"robot <A>","wrist","fixture & base","pin","wrist"};
        for(int i=0;i<5;i++)
        {
            var b=New(tree.GetType().GetElementType());
            int parent=new[]{-1,0,-1,2,0}[i];
            Set(b,"parent",parent); Set(b,"name",names[i]); Set(b,"id","node"+i); Set(b,"IsPart",parent>=0);
            tree.SetValue(b,i);
        }
        var token=CancellationToken.None;
        for(int i=0;i<meshes.Length;i++)
        {
            int group=i==2 || i==3 ? 1 : 0, parent=new[]{1,1,3,3,4,1,1}[i];
            double x=(i==1 || i==3 ? 100 : 0)-group*0.1;
            var p=new[]{new Point3D(x,0,0),new Point3D(x+2,0,0),new Point3D(x,2,0)};
            object m=New(T("SurfaceMesh"),group,i,p,new[]{0,1,2},0xffffffffu,null);
            m.GetType().GetMethod("Build",All).Invoke(m,new object[]{token});
            Set(m,"ExcludedByTool",i==5);
            meshes.SetValue(m,i);
            object body=New(bodies.GetType().GetElementType());
            Set(body,"parent",parent);Set(body,"excluded",i==5);
            Set(body,"name","geom"+i);Set(body,"id","id"+i);
            bodies.SetValue(body,i);
        }
        var scopeType=T("SurfaceMesh+ContactScope");
        var scope=New(scopeType,scopeType.GetField("Default",All).GetValue(null),new[]{6},7);
        var samples=Array.CreateInstance(T("RenderPanel+Sample"),5);
        var basis=Enumerable.Repeat(Matrix3D.Identity,meshes.Length).ToArray();
        for(int i=0;i<samples.Length;i++)
        {
            object s=New(samples.GetType().GetElementType());
            Set(s,"Id",i+1);Set(s,"Seconds",i*.2);Set(s,"Break",i==4);
            Set(s,"Estimated",i==0);Set(s,"Pairs",i==2?0:3);
            var poses=(Matrix3D[])basis.Clone();
            if(i==2) {poses[2].OffsetZ=10;poses[3].OffsetZ=10;}
            Set(s,"Poses",poses);
            samples.SetValue(s,i);
        }
        Func<IList> find=()=>(IList)panel.GetMethod("FindPartContacts",All).Invoke(null,new object[]{samples,basis,meshes,scope,bodies,tree,token});
        var contacts=find();
        Check(contacts.Count==2,"must merge two patches but distinguish namesakes");
        var c=contacts[0];
        foreach (object item in contacts)
        {
            var ranges=(IList)Field(item,"Ranges");
            Check((int)Field(item,"Frames")==4 && ranges.Count==3,"frame and range counts");
            Check((int)Field(ranges[0],"Estimated")==1 && (int)Field(ranges[0],"Frames")==2,"interpolated hit");
        }
        Check(((int[])Field(c,"Faces")).SequenceEqual(new[]{0,2}),"only representative geometry hit faces");
        object shot=c.GetType().GetMethod("Shot",All).Invoke(c,new object[]{basis});
        var indices=(int[])shot.GetType().GetProperty("indices").GetValue(shot);
        Check(indices.SequenceEqual(new[]{0,2}),"only representative geometry pair in shot");
        var output=new StringWriter();
        panel.GetMethod("WriteOverview",All).Invoke(null,new object[]{output,contacts,samples,"png",scope,bodies,0});
        for(int i=0;i<contacts.Count;i++)panel.GetMethod("WriteDetail",All).Invoke(null,new object[]{output,contacts[i],i+1,"png",bodies});
        var html=output.ToString();
        Check(html.Contains("geom0 · PS ID id0 × geom2 · PS ID id2") && html.Contains("geom1") && html.Contains("geom3"),"captured pair vs. historical geometries");
        Check(html.Contains("robot &lt;A&gt;") && html.Contains("fixture &amp; base") && html.Contains("node4") && html.Contains("node1"),"escaped resource paths and IDs");
        Check(html.Contains("id='p2'") && !html.Contains("id='p3'") && !html.Contains("geom5") && !html.Contains("geom6"),"HTML sections");
        // A custom set can present the second contact with the same two parts in reverse order.
        var normal=scope;
        scope=New(scopeType,"custom","A/B",7,new[]{0,3},new[]{1,2});
        var reversed=find();
        Check(reversed.Count==1 && ((int[])Field(reversed[0],"Faces")).Length==2,"unordered part key");
        scope=normal;
        Set(tree.GetValue(1),"IsPart",false);
        Check(find().Count==3,"geometry fallback");
        Console.WriteLine("PASS 12 geometry-pair hits -> 2 part pairs; 4 frames, 3 ranges each. Isolation, fallback and HTML OK.");
    }
}
