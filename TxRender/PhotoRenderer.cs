using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Media3D;
using V = System.Windows.Media.Media3D.Vector3D;

namespace TxTools.TxRender
{
    internal sealed class PhotoSettings
    {
        public int Frame { get; set; }
        public int Pair { get; set; }
        public int Finish { get; set; }
        public int Size { get; set; }
        public int Samples { get; set; }
        public bool Ground { get; set; }
        public bool Shadows { get; set; }
        public bool Isolated { get; set; }
        public double Aspect { get; set; }
        public double Zoom { get; set; }
        public double Radius { get; set; }
        public double Exposure { get; set; }
        public double LightRadius { get; set; }
        public double Softness { get; set; } = 1;
        public double[] Sun { get; set; }
        public double[] Power { get; set; }
        public double[] Point { get; set; }
        public double[] Center { get; set; }
        public double[][] Axes { get; set; }

        internal void Validate()
        {
            bool Range(double x, double min, double max) => x >= min && x <= max;
            bool Triplet(double[] v) => v?.Length == 3 && Array.TrueForAll(v, x => Range(x,-1e15,1e15));
            bool Direction(double[] v) => Triplet(v) && Math.Abs(v[0]*v[0]+v[1]*v[1]+v[2]*v[2]-1)<.001;
            if ((Size != 1280 && Size != 1920 && Size != 3840) || (Samples != 4 && Samples != 16 && Samples != 64) ||
                !Range(Aspect,.001,1000) || !Range(Zoom,.03,10000) || !Range(Radius,.001,1e14) ||
                !Range(LightRadius,.001,1e14) || !Range(Exposure,.4,1.8) || !Range(Finish,0,2) ||
                !Range(Softness,0,2) || !Triplet(Power) || !Array.TrueForAll(Power,x => Range(x,0,2.5)) ||
                !Direction(Sun) || !Triplet(Point) || !Triplet(Center) || Axes?.Length != 3 || !Array.TrueForAll(Axes,Direction))
                throw new ArgumentException("渲染参数无效，请重新适配视图。");
        }

        internal Size Resolution(int edge) => Aspect >= 1
            ? new Size(edge, Math.Max(1,(int)Math.Round(edge/Aspect)))
            : new Size(Math.Max(1,(int)Math.Round(edge*Aspect)), edge);
    }

    // All lighting and radiance calculations use linear RGB. PS world distances are in mm.
    internal sealed class PhotoRenderer
    {
        private readonly SurfaceMesh.RayTree tree;
        private readonly PhotoSettings settings;
        private readonly V right, up, view, sun;
        private readonly Point3D center, bulb;
        private readonly double bias;
        private static readonly V White = new V(1,1,1);
        private static readonly V Warm = new V(1,.90,.78);
        private static readonly V Cool = new V(.72,.84,1);
        private static readonly double[] linear = Enumerable.Range(0,256).Select(x => Math.Pow(x/255.0,2.2)).ToArray();

        internal PhotoRenderer(SurfaceMesh.RayTree tree, PhotoSettings settings)
        {
            this.tree = tree;
            this.settings = settings;
            V Vector(double[] a) => new V(a[0],a[1],a[2]);
            right = Vector(settings.Axes[0]);
            up = Vector(settings.Axes[1]);
            view = Vector(settings.Axes[2]);
            center = (Point3D)Vector(settings.Center);
            sun = Vector(settings.Sun);
            bulb = (Point3D)Vector(settings.Point);
            bias = Math.Max(1e-5,settings.LightRadius*1e-7);
        }

        private static V Mul(V a,V b) => new V(a.X*b.X,a.Y*b.Y,a.Z*b.Z);
        private static V Unit(V v) => v / Math.Sqrt(Math.Max(1e-30,v.LengthSquared));
        private static double Dot(V a,V b) => V.DotProduct(a,b);
        private static double Sat(double x) => Math.Min(1,Math.Max(0,x));
        private static double Sqr(double x) => x*x;
        private static double Fifth(double x) => x*Sqr(x*x);

        // Scrambled low discrepancy samples, independent of tile scheduling.
        private struct Sampler
        {
            private uint state;
            private readonly int sample;
            internal Sampler(int pixel, int sample)
            {
                this.sample = sample;
                state = unchecked((uint)pixel*747796405u+2891336453u);
                state = unchecked(((state >> (int)((state >> 28)+4)) ^ state)*277803737u);
                state ^= state >> 22;
            }

            internal double Next(int prime)
            {
                state = unchecked(state*1664525+1013904223);
                double x = state*(1.0/4294967296.0), scale = 1.0/prime;
                for (int i = sample; i > 0; i /= prime) { x += i%prime*scale; scale /= prime; }
                return x - Math.Floor(x);
            }
        }

        private static V Cone(V axis, double radius, double azimuth)
        {
            V tangent = Unit(Math.Abs(axis.Z)<.95 ? new V(-axis.Y,axis.X,0) : new V(0,-axis.Z,axis.Y));
            var side = V.CrossProduct(axis,tangent);
            double phi = 2*Math.PI*azimuth;
            return axis*Math.Sqrt(1-radius*radius) + radius*(Math.Cos(phi)*tangent + Math.Sin(phi)*side);
        }

        private V Sky(V d, bool reflection)
        {
            double t = .5+.5*d.Z;
            V sky = new V(.21,.19,.17)*(1-t) + new V(.58,.68,.82)*t;
            if (reflection)
            {
                // Broad studio softboxes break up polished surfaces.
                double panel = Math.Pow(Sat(Dot(d,new V(-.61,-.32,.724))),18)
                    + Math.Pow(Sat(Dot(d,new V(.84,.16,.518))),32);
                sky += 2.6*panel*White;
            }
            return sky;
        }

        private struct Surface
        {
            internal Point3D P;
            internal V N, Diffuse, Specular;
            internal double Roughness;
            internal uint Material;
        }

        private bool Find(Point3D from, V direction, out Surface s, bool primary)
        {
            s = default;
            double distance = primary ? 16*settings.Radius : double.PositiveInfinity;
            double floor = settings.Ground && direction.Z < -1e-6 && from.Z > 0 ? -from.Z/direction.Z : double.PositiveInfinity;
            // From above, the ground is a cover layer: rays stop at Z=0 and below-ground geometry is hidden.
            bool cover = settings.Ground && view.Z > .02;
            double limit = primary ? (cover ? Math.Min(distance, floor) : distance) : floor;
            bool hitSurface = tree.Trace(from,direction,limit,out var hit);
            if (hitSurface && cover && from.Z + hit.Distance*direction.Z < -bias) hitSurface = false;
            if (hitSurface)
            {
                uint color = hit.Color;
                s.Material = color;
                var baseColor = new V(linear[color & 255],linear[(color>>8)&255],linear[(color>>16)&255]);
                double metal = settings.Finish == 1 ? .78 : .03;
                s.N = hit.Normal;
                s.Diffuse = baseColor*((1-metal)*.96);
                s.Specular = (.04*(1-metal))*White + metal*baseColor;
                s.Roughness = settings.Finish == 1 ? .25 : settings.Finish == 0 ? .41 : .78;
                distance = hit.Distance;
            }
            else if (floor < double.PositiveInfinity)
            {
                distance = floor;
                s.N = new V(0,0,1);
                s.Material = 0xff8a9199;
                s.Diffuse = new V(.36,.39,.43);
                s.Specular = .035*White;
                s.Roughness = .72;
            }
            else return false;
            s.P = from + distance*direction + bias*s.N;
            return true;
        }

        // GGX microfacet BRDF with Schlick Fresnel and Smith masking.
        private V Direct(in Surface s, V eye, V l, V intensity, double limit, bool diffuseOnly)
        {
            double nl = Dot(s.N,l);
            if (nl <= 0 || (settings.Shadows && tree.Trace(s.P,l,limit,out _,true))) return default;
            if (diffuseOnly) return Mul(s.Diffuse,intensity)*nl;
            var h = Unit(eye+l);
            double nv = Math.Max(.001,Dot(s.N,eye)), nh = Sat(Dot(s.N,h)), a2 = Sqr(Sqr(s.Roughness));
            double distribution = a2 / Sqr(nh*nh*(a2-1)+1);
            double k = Sqr(s.Roughness+1)/8;
            double visibility = .25/((nl*(1-k)+k)*(nv*(1-k)+k));
            V fresnel = s.Specular+(White-s.Specular)*Fifth(1-Sat(Dot(eye,h)));
            return Mul(intensity,s.Diffuse + fresnel*Math.Min(20,distribution*visibility))*nl;
        }

        private V Illuminate(in Surface s, V eye, V sunSample, Point3D pointSample, bool secondary)
        {
            V light = default;
            if (settings.Power[1] > 0)
                light += Direct(s,eye,sunSample,Warm*settings.Power[1],double.PositiveInfinity,secondary);
            if (settings.Power[2] > 0)
            {
                V delta = pointSample-s.P;
                double distance = Math.Max(bias,delta.Length);
                double intensity = settings.Power[2]/(.08+Sqr(distance/settings.LightRadius));
                light += Direct(s,eye,delta/distance,Cool*intensity,distance,secondary);
            }
            return light;
        }

        private V Bounce(Point3D origin, V direction, V sunSample, Point3D pointSample, bool glossy)
        {
            if (!Find(origin,direction,out var other,false)) return Sky(direction,glossy)*settings.Power[0];
            V reflected = Illuminate(other,-direction,sunSample,pointSample,true);
            return reflected*(glossy ? 1 : settings.Power[0]) + .35*settings.Power[0]*Mul(other.Diffuse,Sky(other.N,false));
        }

        private V Sample(Point3D origin, ref Sampler rng, out uint guide)
        {
            guide = 0;
            if (!Find(origin,-view,out var s,true)) return new V(.40,.49,.62) + .25*settings.Power[0]*Sky(-view,false);
            uint tag = unchecked(s.Material*2654435761u) & 0xff000000u;
            guide = tag | (uint)(127+126*s.N.X) | (uint)(127+126*s.N.Y)<<8 | (uint)(127+126*s.N.Z)<<16;
            V source = Cone(sun,.065*settings.Softness*Math.Sqrt(rng.Next(5)),rng.Next(7));
            double z = 2*rng.Next(11)-1, phi = 2*Math.PI*rng.Next(13), a = Math.Sqrt(1-z*z);
            var point = bulb + settings.LightRadius*.025*settings.Softness*new V(a*Math.Cos(phi),a*Math.Sin(phi),z);
            V radiance = Illuminate(s,view,source,point,false);
            double ambient = settings.Power[0];
            if (ambient > 0)
            {
                // Cosine-weighted Lambertian bounce with occlusion and colour transfer.
                V diffuse = Cone(s.N,Math.Sqrt(rng.Next(17)),rng.Next(19));
                V indirect = Bounce(s.P,diffuse,source,point,false);
                radiance += Mul(s.Diffuse,indirect);
            }
            double nv = Sat(Dot(view,s.N));
            V fresnel = s.Specular+(White-s.Specular)*Fifth(1-nv);
            if (s.Roughness < .6 || nv < .5)
            {
                V mirror = s.N*(2*nv)-view;
                V reflected = Cone(mirror,Sqr(s.Roughness)*Math.Sqrt(rng.Next(23)),rng.Next(29));
                if (Dot(reflected,s.N) > 0)
                    radiance += Mul(fresnel,Bounce(s.P,reflected,source,point,true))*(1-.45*s.Roughness);
            }
            return radiance;
        }

        private static byte Encode(double x)
        {
            // Filmic highlight roll-off followed by display encoding.
            x = Math.Max(0,x*.78);
            double mapped = Sat((x*(2.51*x+.03))/(x*(2.43*x+.59)+.14));
            return (byte)Math.Round(255*Math.Pow(mapped,1/2.2));
        }

        // Filter noise within a surface only. Keep subpixel silhouettes and material transitions intact.
        private static byte[] Denoise(byte[] pixels, uint[] guides, int width, int height, int samples, ParallelOptions options)
        {
            var output = new byte[pixels.Length];
            double falloff = 1.0/(samples == 64 ? 600 : samples == 16 ? 1800 : 3400);
            Parallel.For(0,height,options,y =>
            {
                for (int x = 0; x < width; x++)
                {
                    int i = y*width+x, p = i*4;
                    uint guide = guides[i];
                    if (guide == uint.MaxValue)
                    {
                        Buffer.BlockCopy(pixels,p,output,p,4);
                        continue;
                    }
                    double total = 0, b = 0, g = 0, r = 0;
                    for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++)
                    {
                        if ((uint)(x+dx) >= width || (uint)(y+dy) >= height) continue;
                        int j = i+dy*width+dx, q = j*4;
                        uint other = guides[j];
                        if ((guide>>24) != (other>>24)) continue;
                        double slope = Sqr((byte)guide-(byte)other) + Sqr((byte)(guide>>8)-(byte)(other>>8))
                            + Sqr((byte)(guide>>16)-(byte)(other>>16));
                        double difference = Sqr(pixels[p]-pixels[q])+Sqr(pixels[p+1]-pixels[q+1])+Sqr(pixels[p+2]-pixels[q+2]);
                        double weight = 1/(1+.24*(dx*dx+dy*dy)+slope*.006+Sqr(difference*falloff));
                        total += weight;
                        b += weight*pixels[q]; g += weight*pixels[q+1]; r += weight*pixels[q+2];
                    }
                    output[p] = (byte)(b/total+.5);
                    output[p+1] = (byte)(g/total+.5);
                    output[p+2] = (byte)(r/total+.5);
                    output[p+3] = 255;
                }
            });
            return output;
        }

        internal Bitmap Render(int edge, int samples, CancellationToken token, Action<int> progress)
        {
            var size = settings.Resolution(edge);
            int width = size.Width, height = size.Height;
            double pixel = 2*settings.Radius/(Math.Min(width,height)*settings.Zoom);
            Point3D corner = center + 8*settings.Radius*view + pixel*(.5*height*up-.5*width*right);
            var data = new byte[checked(width*height*4)];
            var guides = new uint[width*height];
            int rows = 0;
            var options = new ParallelOptions { CancellationToken = token,
                MaxDegreeOfParallelism = Math.Max(1,System.Environment.ProcessorCount-1) };
            Parallel.For(0,height,options,y =>
            {
                for (int x = 0; x < width; x++)
                {
                    token.ThrowIfCancellationRequested();
                    int index = y*width+x;
                    V color = default;
                    for (int i = 0; i < samples; i++)
                    {
                        var rng = new Sampler(index,i);
                        var start = corner + pixel*((x+rng.Next(2))*right-(y+rng.Next(3))*up);
                        color += Sample(start,ref rng,out var guide);
                        if (i == 0) guides[index] = guide;
                        else if ((guides[index]>>24) != (guide>>24)) guides[index] = uint.MaxValue;
                    }
                    color *= settings.Exposure/samples;
                    data[index*4] = Encode(color.Z);
                    data[index*4+1] = Encode(color.Y);
                    data[index*4+2] = Encode(color.X);
                    data[index*4+3] = 255;
                }
                int done = Interlocked.Increment(ref rows);
                if (done%Math.Max(1,height/100)==0) progress?.Invoke(98*done/height);
            });
            if (samples > 1) data = Denoise(data,guides,width,height,samples,options);
            token.ThrowIfCancellationRequested();
            var bitmap = new Bitmap(width,height,PixelFormat.Format32bppArgb);
            try
            {
                var bits = bitmap.LockBits(new Rectangle(0,0,width,height),ImageLockMode.WriteOnly,bitmap.PixelFormat);
                try { Marshal.Copy(data,0,bits.Scan0,data.Length); }
                finally { bitmap.UnlockBits(bits); }
                return bitmap;
            }
            catch { bitmap.Dispose(); throw; }
        }
    }
}
