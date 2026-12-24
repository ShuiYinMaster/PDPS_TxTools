using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using TxTools.Agent.Core;

namespace TxTools.TxRender
{
    internal sealed partial class RenderPanel
    {
        private CancellationTokenSource production;
        private TaskCompletionSource<string> pendingImage;
        private int imageSerial;

        private void CancelProduction()
        {
            production?.Cancel();
            pendingImage?.TrySetCanceled();
        }

        private bool HandleProduction(string message)
        {
            if (message.StartsWith("pixels:",StringComparison.Ordinal))
            {
                int i=message.IndexOf(':',7);
                if (i>7 && int.TryParse(message.Substring(7,i-7),out int id) && id==imageSerial)
                    pendingImage?.TrySetResult(message.Substring(i+1));
                return true;
            }
            if (message=="abort") { CancelProduction(); return true; }
            if (production!=null) return message!="stop";
            if (!message.StartsWith("produce:",StringComparison.Ordinal)) return false;
            Produce(message.Substring(8));
            return true;
        }

        // Only one image can be outstanding. Neither encoding nor disk I/O blocks the PS thread.
        private string RequestImage(object payload,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var completion=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            BeginInvoke(new Action(()=>
            {
                if (token.IsCancellationRequested) return;
                try
                {
                    scene.CheckDocument();
                    pendingImage=completion;
                    Send(new {type="shot",serial=++imageSerial,payload});
                }
                catch (Exception e) { completion.TrySetException(e); }
            }));
            if (!completion.Task.Wait(90000,token)) throw new TimeoutException("图像输出超时。");
            var image=completion.Task.GetAwaiter().GetResult();
            if (image.StartsWith("error:",StringComparison.Ordinal)) throw new InvalidDataException(image.Substring(6));
            if (!image.StartsWith("iVBORw0KGgo",StringComparison.Ordinal) || image.Length>64000000)
                throw new InvalidDataException("输出帧格式无效。");
            return image;
        }

        private async void Produce(string json)
        {
            var job=production=new CancellationTokenSource();
            var token=job.Token;
            string message=null,tmp=null;
            try
            {
                if (current==null || current.Scope!=scope || Pending || seeking!=null || requested!=null || reread)
                    throw new InvalidOperationException("请等待当前视图更新或报告导出完成。");
                var options=JObject.Parse(json);
                bool video=(string)options["kind"]=="video";
                if (history.Count==0 || (int)options["last"]!=history.Last.Value.Id)
                    throw new InvalidOperationException("时间轴已更新，请先暂停同步后再输出。");
                paused=true;
                contactJob?.Cancel();
                gapJob?.Cancel();
                Send(new {type="pause",paused});
                var marks=history.ToArray();
                var basis=basisPoses;
                var meshes=scene.Meshes.ToArray();
                var bodies=scene.Metadata.ToArray();
                var tree=scene.Tree.ToArray();
                int toolErrors=scene.ToolReadErrors;
                var filter=scope;
                int fps=(int?)options["fps"]??30,width=(int?)options["width"]??1920,total=(int?)options["frames"]??0;
                if (video && ((width!=1280 && width!=1920) || (fps!=24 && fps!=30 && fps!=60) || total<=0))
                    throw new InvalidDataException("请检查分辨率、帧率和录制区间。");
                var folder=DocxExportTool.GetExportDir();
                Directory.CreateDirectory(folder);
                string file=Path.Combine(folder,(video?"TxRender_":"TxRender_Contacts_")+DateTime.Now.ToString("yyyyMMdd_HHmmss_fff")+
                    "_"+Guid.NewGuid().ToString("N").Substring(0,6));
                string ext=video?".mp4":".html";
                tmp=file+".partial"+ext;
                await Task.Run(()=>
                {
                    if(video)
                    {
                        using var writer=new Mp4Writer(tmp,width,width*9/16,fps);
                        for(int i=0;i<total;i++)
                        {
                            var png=RequestImage(new {kind="video",index=i,total},token);
                            writer.Write(Convert.FromBase64String(png));
                        }
                        writer.Finish();
                    }
                    else
                    {
                        var contacts=FindPartContacts(marks,basis,meshes,filter,bodies,tree,token);
                        if(contacts.Count==0) throw new InvalidOperationException("缓存区间没有可输出的干涉零部件对。");
                        using var output=new StreamWriter(tmp,false,new UTF8Encoding(false));
                        var overview=RequestImage(new {kind="overview",total=contacts.Count,
                            indices=contacts.SelectMany(c=>c.Bodies).Distinct().ToArray(),
                            points=contacts.Select(s=>new[]{s.Point.X,s.Point.Y,s.Point.Z}).ToArray()},token);
                        WriteOverview(output,contacts,marks,overview,filter,bodies,toolErrors);
                        for(int i=0;i<contacts.Count;i++)
                        {
                            string png=RequestImage(new {kind="detail",index=i+1,total=contacts.Count,site=contacts[i].Shot(basis)},token);
                            WriteDetail(output,contacts[i],i+1,png,bodies);
                        }
                        output.Write("</body></html>");
                    }
                },token);
                token.ThrowIfCancellationRequested();
                scene.CheckDocument();
                File.Move(tmp,file+ext);
                tmp=null;
                message="已保存 "+file+ext;
            }
            catch (OperationCanceledException) { message="已取消输出。"; }
            catch (Exception e) { message="输出失败。"+e.GetBaseException().Message; }
            finally
            {
                if(tmp!=null)
                    try { if(File.Exists(tmp))File.Delete(tmp); }
                    catch(Exception) { message+=" 未完成文件 "+tmp; }
                pendingImage=null;
                production=null;
                job.Dispose();
                if (!IsDisposed && !Disposing && view.CoreWebView2!=null)
                    Send(new { type="produced", text=message });
            }
        }
    }
}
