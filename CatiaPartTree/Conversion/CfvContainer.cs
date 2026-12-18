using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace TxTools.CatiaPartTree.Conversion
{
    internal static class CfvContainer
    {
        internal sealed class Record { public int Id,Kind,Parent;public string Name;public byte[] Data; }
        internal static int BE(byte[] d,int p){Range(d,p,4);uint v=(uint)d[p]<<24|(uint)d[p+1]<<16|(uint)d[p+2]<<8|d[p+3];return unchecked((int)v);}
        internal static void Range(byte[] d,int p,int n){if(p<0||n<0||p>d.Length-n)throw new InvalidDataException("Native data truncated");}
        internal static int Find(byte[] d, byte[] value, int start, int end)
        {
            while (start <= end - value.Length)
            {
                int p = Array.IndexOf(d, value[0], start, end - start - value.Length + 1);
                if (p < 0) break;
                int i = 1;
                while (i < value.Length && d[p + i] == value[i]) i++;
                if (i == value.Length) return p;
                start = p + 1;
            }
            return -1;
        }
        internal static byte[] Slice(byte[] d,int p,int n){Range(d,p,n);var result=new byte[n];Buffer.BlockCopy(d,p,result,0,n);return result;}
        static readonly byte[] V5Magic=Encoding.ASCII.GetBytes("V5_CFV2\0");
        private static readonly byte[] ProductContainer = Encoding.ASCII.GetBytes("CATProdCont\0CATFeatCont\0");
        internal static bool HasProductIdentity(string path, string identity)
        {
            try
            {
                using (var stream = File.OpenRead(path))
                {
                    var data = new byte[65536];
                    int kept = 0, count;
                    while ((count = stream.Read(data, kept, data.Length - kept)) > 0)
                    {
                        int end = kept + count;
                        int offset = Find(data, ProductContainer, 0, end);
                        if (offset >= 0)
                        {
                            int pos = offset + ProductContainer.Length;
                            while (pos < end && data[pos] == 0) pos++;
                            if (pos <= end - 24 && data[pos] == 3 && data[pos + 2] == 0xf7)
                                return BitConverter.ToString(data, pos + 8, 16) == identity;
                        }
                        kept = Math.Min(64, end);
                        Buffer.BlockCopy(data, end - kept, data, 0, kept);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            return false;
        }
        // CATPart 的 CFV 目录里 "ASMPRODUCT" 记录后紧跟一个长度前缀（含长度字节本身）
        // 的 UTF-8 名称，即 CATIA 树里显示的产品/零件名，可与文件名不同。CGR 只保存几何，
        // 不含该记录，因此 CGR 仍以文件名命名。
        static readonly byte[] ProductMarker=Encoding.ASCII.GetBytes("ASMPRODUCT");
        internal static string ProductName(byte[] data)
        {
            if(data==null||data.Length<32)return null;
            for(int p=Find(data,ProductMarker,0,data.Length);p>=0;p=Find(data,ProductMarker,p+1,data.Length))
            {
                int position=p+ProductMarker.Length;
                if(position>=data.Length)return null;
                int length=data[position]-1;
                if(length<=0||length>200||position+1+length>data.Length)continue;
                string name=Encoding.UTF8.GetString(data,position+1,length).Trim();
                if(name.Length!=0&&name.All(character=>!char.IsControl(character)&&character!='\uFFFD'))return name;
            }
            return null;
        }
        static string Hex(byte[] d,int p,int n)
        {
            if(p<0||p>d.Length-n)return "-";
            var text=new StringBuilder(n*2);for(int i=0;i<n;i++)text.Append(d[p+i].ToString("x2"));return text.ToString();
        }
        static bool IsDirectory(byte[] d,int p)
        {
            // Container revisions beyond CB0001 keep the directory framing; the
            // version itself is reported only when the table cannot be parsed.
            return p>=64&&p+16<=d.Length&&Encoding.ASCII.GetString(d,p,11)=="CATIA_V5 CB";
        }
        static void Locate(byte[] d,out int directory,out int length)
        {
            int headerDirectory=BE(d,8),headerLength=BE(d,12);
            bool footer=d.Length>=12&&Encoding.ASCII.GetString(d,d.Length-8,8)=="CB__END\0";
            int footerLength=footer?BE(d,d.Length-12):-1;
            // The trailing record repeats the directory length, so the block can be
            // located from the file tail even when the header words are stale.
            if(footer&&footerLength>=64&&footerLength<=d.Length-64&&IsDirectory(d,d.Length-footerLength))
            {directory=d.Length-footerLength;length=footerLength;return;}
            // Header candidate also accepts a directory followed by extra bytes.
            if(headerLength>=64&&headerDirectory>=64&&(long)headerDirectory+headerLength<=d.Length&&IsDirectory(d,headerDirectory))
            {directory=headerDirectory;length=headerLength;return;}
            int nested=0;for(int p=Find(d,V5Magic,8,d.Length);p>=0&&nested<16;p=Find(d,V5Magic,p+1,d.Length))nested++;
            throw new InvalidDataException("CFV final directory mismatch（文件 "+d.Length+" 字节，头部目录 "+headerDirectory+"+"+headerLength+"，尾部 "+(footer?"CB__END 长度 "+footerLength:"缺少 CB__END")+
                "，头部目录处 "+Hex(d,headerDirectory,16)+"，嵌套 V5_CFV2 "+nested+" 处）");
        }
        internal static List<Record> Container(byte[] d)
        {
            if(d.Length<80||Encoding.ASCII.GetString(d,0,8)!="V5_CFV2\0")
                throw new NotSupportedException("Expected native CFV2（文件 "+d.Length+" 字节，首部 "+Hex(d,0,8)+"）");
            int directory,length;Locate(d,out directory,out length);int end=directory+length-12;
            var records=new List<Record>();int previousEnd=-1;
            long total=0;
            for(int p=directory+64;p+86<=end;)
            {
                int n=BE(d,p);if(n<86||(n-86)%20!=0||n>end-p){p++;continue;}
                int id=BE(d,p+4),kind=(d[p+8]<<8)|d[p+9],count=BE(d,p+82);
                if(id<1||kind>2||count!=(n-86)/20){p++;continue;}
                string name=null;int parent=0;
                if(previousEnd>=0)
                {
                    parent=BE(d,previousEnd);int s=previousEnd+80;int bytes=BE(d,previousEnd+76);
                    if(bytes>=2&&bytes%2==0&&s<=p&&bytes==p-s)
                    {
                        if(d[s]==0&&(d[s+1]==3||d[s+1]==5))s+=2;
                    }
                    else if(parent==0)s=previousEnd+86;else s=p;
                    if(s+2<=p&&d[p-2]==0&&d[p-1]==0){name=Encoding.BigEndianUnicode.GetString(d,s,p-s-2);if(name.Any(char.IsControl))name=null;}
                }
                var stream=new MemoryStream();int logical=0;
                for(int i=0;i<count;i++)
                {
                    int e=p+86+i*20,physical=BE(d,e),stored=BE(d,e+4),repeated=BE(d,e+8),offset=BE(d,e+12);
                    // Real parts keep a named-stream segment after the directory block,
                    // so extent data may live on either side of it. Only the file
                    // bounds themselves constrain the physical range.
                    if(stored<0||stored!=repeated||physical<64||(long)physical+stored>d.Length||(kind==2&&offset!=logical))
                        throw new InvalidDataException("Invalid CFV extent（记录 "+id+" 类型 "+kind+" 名称 "+(name??"?")+" extent "+i+"：物理 "+physical+"，长度 "+stored+"，重复 "+repeated+"，逻辑偏移 "+offset+"/"+logical+"，文件 "+d.Length+"）");
                    if((total+=stored)>d.Length)throw new InvalidDataException("CFV 数据流总长度超过文件长度。");
                    stream.Write(d,physical,stored);logical=checked(logical+stored);
                }
                if(kind==2&&logical!=BE(d,p+14))throw new InvalidDataException("CFV stream length mismatch");
                records.Add(new Record{Id=id,Kind=kind,Parent=parent,Name=name,Data=stream.ToArray()});previousEnd=p+n;p+=n;
            }
            if(records.Count==0||records.Select(r=>r.Id).Distinct().Count()!=records.Count||records.Where((r,i)=>r.Id!=i+1).Any())
                throw new InvalidDataException("Incomplete CFV allocation table（目录 "+directory+"+"+length+"，标签 "+Hex(d,directory,16)+"，记录 "+records.Count+"，名称 "+string.Join(",",records.Take(6).Select(r=>r.Name??"?"))+"）");
            return records;
        }
    }
}
