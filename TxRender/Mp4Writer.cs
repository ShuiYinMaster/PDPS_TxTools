using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace TxTools.TxRender
{
    // One sink on a single MTA worker, with timestamps independent of rendering throughput.
    internal sealed class Mp4Writer : IDisposable
    {
        [DllImport("mfplat.dll")] private static extern int MFStartup(int version, int flags);
        [DllImport("mfplat.dll")] private static extern int MFShutdown();
        [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out IntPtr media);
        [DllImport("mfplat.dll")] private static extern int MFCreateMemoryBuffer(int size,out IntPtr buffer);
        [DllImport("mfplat.dll")] private static extern int MFCreateSample(out IntPtr sample);
        [DllImport("mfreadwrite.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
        private static extern int MFCreateSinkWriterFromURL(string path,IntPtr stream,IntPtr attributes,out IntPtr sink);

        // Native COM slots include IUnknown. IMFMediaType and IMFSample both inherit IMFAttributes.
        private delegate int SetGuid(IntPtr p,ref Guid key,ref Guid value);
        private delegate int SetInt(IntPtr p,ref Guid key,int value);
        private delegate int SetLong(IntPtr p,ref Guid key,long value);
        private delegate int AddStream(IntPtr p,IntPtr type,out int stream);
        private delegate int InputType(IntPtr p,int stream,IntPtr type,IntPtr options);
        private delegate int WriteSample(IntPtr p,int stream,IntPtr sample);
        private delegate int Action(IntPtr p);
        private delegate int Timestamp(IntPtr p,long value);
        private delegate int AddBuffer(IntPtr p,IntPtr buffer);
        private delegate int LockBuffer(IntPtr p,out IntPtr address,out int capacity,out int length);
        private delegate int SetLength(IntPtr p,int length);

        private static T Method<T>(IntPtr p,int slot) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(p),slot*IntPtr.Size));
        private static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);
        private static void Release(ref IntPtr p)
        {
            if (p==IntPtr.Zero) return;
            Marshal.Release(p);
            p=IntPtr.Zero;
        }

        private IntPtr sink;
        private bool started;
        private readonly int width,height,fps,stream;
        internal int Count { get; private set; }

        internal Mp4Writer(string path,int w,int h,int rate)
        {
            width=w; height=h; fps=rate;
            Check(MFStartup(0x20070,0));
            started=true;
            IntPtr output=IntPtr.Zero,input=IntPtr.Zero;
            try
            {
                Check(MFCreateSinkWriterFromURL(path,IntPtr.Zero,IntPtr.Zero,out sink));
                Check(MFCreateMediaType(out output));
                Configure(output,true);
                Check(Method<AddStream>(sink,3)(sink,output,out stream));
                Check(MFCreateMediaType(out input));
                Configure(input,false);
                Check(Method<InputType>(sink,4)(sink,stream,input,IntPtr.Zero));
                Check(Method<Action>(sink,5)(sink));
            }
            catch { Dispose(); throw; }
            finally { Release(ref output); Release(ref input); }
        }

        private void Configure(IntPtr p,bool output)
        {
            void Type(Guid key, Guid value) => Check(Method<SetGuid>(p,24)(p,ref key,ref value));
            void Value(Guid key,int value) => Check(Method<SetInt>(p,21)(p,ref key,value));
            void Ratio(Guid key,int a,int b) => Check(Method<SetLong>(p,22)(p,ref key,((long)a<<32)|(uint)b));
            Type(new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"),new Guid("73646976-0000-0010-8000-00aa00389b71"));
            Type(new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5"),
                new Guid(output?"34363248-0000-0010-8000-00aa00389b71":"00000016-0000-0010-8000-00aa00389b71"));
            Ratio(new Guid("1652c33d-d6b2-4012-b834-72030849a37d"),width,height);
            Ratio(new Guid("c459a2e8-3d2c-4e44-b132-fee5156c7bb0"),fps,1);
            Ratio(new Guid("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6"),1,1);
            Value(new Guid("e2724bb8-e676-4806-b4b2-a8d6efb44ccd"),2);
            if (output) Value(new Guid("20332624-fb0d-4d9e-bd0d-cbf6786c102e"),width*height*fps/5);
            else Value(new Guid("644b4e48-1e02-4516-b0eb-c01ca9d49ac6"),width*4);
        }

        private long Time(int index) => index*10000000L/fps;

        internal void Write(byte[] png)
        {
            using var data=new MemoryStream(png,false);
            using var image=new Bitmap(data);
            if (image.Width!=width || image.Height!=height) throw new InvalidDataException("动画帧尺寸发生变化。");
            IntPtr sample=IntPtr.Zero,buffer=IntPtr.Zero;
            try
            {
                int size=width*height*4;
                Check(MFCreateMemoryBuffer(size,out buffer));
                Check(Method<LockBuffer>(buffer,3)(buffer,out var ptr,out _,out _));
                try
                {
                    using var target=new Bitmap(width,height,width*4,PixelFormat.Format32bppRgb,ptr);
                    using var graphics=Graphics.FromImage(target);
                    graphics.Clear(Color.FromArgb(32,47,64));
                    graphics.DrawImageUnscaled(image,0,0);
                }
                finally { Check(Method<Action>(buffer,4)(buffer)); }
                Check(Method<SetLength>(buffer,6)(buffer,size));
                Check(MFCreateSample(out sample));
                Check(Method<AddBuffer>(sample,42)(sample,buffer));
                Check(Method<Timestamp>(sample,36)(sample,Time(Count)));
                Check(Method<Timestamp>(sample,38)(sample,Time(Count+1)-Time(Count)));
                Check(Method<WriteSample>(sink,6)(sink,stream,sample));
                Count++;
            }
            finally { Release(ref sample); Release(ref buffer); }
        }

        internal void Finish() => Check(Method<Action>(sink,11)(sink));

        public void Dispose()
        {
            Release(ref sink);
            if (started) MFShutdown();
            started=false;
        }
    }
}
