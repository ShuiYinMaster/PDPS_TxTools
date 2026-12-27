using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tecnomatix.Engineering;
using TxAgent.Core;
using TxTools.Agent.Core;
using TxTools.CatiaPartTree.Core;
using TxTools.Common.TreeWorkflow;
using TxTools.ProcessDesigner;
using TxTools.ResourceImporter;
using TxTools.WeldPointImporter;

namespace TxTools.Agent.Tools
{
    internal sealed class DesignerImportPlan
    {
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal readonly string Conversation = AgentContext.CurrentConvId();
        internal readonly DateTime Expires = DateTime.UtcNow.AddMinutes(10);
        internal DesignerTree Tree;
        internal (int Session, int Project, int Library) Target;
        internal string Root, Folder, Name;
        internal string[] Files;
        internal ImportPoint[] Points;
        internal bool SkipHidden;
        private (long Size, DateTime Modified)[] _versions;

        internal static string[] FilesForWindow(string id, JToken files)
        {
            if (files == null) return null;
            if (id != "pd_resource") throw new ArgumentException("窗口仅 pd_resource 接受 files。");
            return ReadFiles(files, false);
        }

        private static string[] ReadFiles(JToken files, bool parts)
        {
            if (!(files is JArray paths) || paths.Count == 0 || (parts && paths.Count != 1))
                throw new ArgumentException("零件需要一个装配文件，资源需要至少一个模型文件。");
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in paths)
            {
                string path = item.Type == JTokenType.String ? (string)item : null;
                if (!Path.IsPathRooted(path) || !File.Exists(path))
                    throw new FileNotFoundException("请提供存在的模型文件绝对路径：" + path);
                path = Path.GetFullPath(path);
                bool supported = parts
                    ? new[] { ".catproduct", ".3dxml", ".step", ".stp" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)
                    : ResourceConversion.Supports(path);
                if (!supported) throw new ArgumentException("不支持的模型格式：" + path);
                if (!seen.Add(path)) throw new ArgumentException("重复文件：" + path);
                result.Add(path);
            }
            return result.ToArray();
        }

        private (long, DateTime)[] Versions() => Files.Select(path =>
        {
            var file = new FileInfo(path);
            return (file.Length, file.LastWriteTimeUtc);
        }).ToArray();

        internal void ReadSource(JObject input)
        {
            if (Tree == DesignerTree.Mfg)
            {
                if (input["files"] != null || input["name"] != null || input["skip_hidden"] != null)
                    throw new ArgumentException("焊点仅接受 points 或 file_id。");
                Points = PreviewWeldImportTool.Read(input);
                if (Points.Length < 1 || Points.Length > 2000 || Points.Any(p => string.IsNullOrWhiteSpace(p.Name))
                    || Points.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Points.Length)
                    throw new ArgumentException("每批 1–2000 个焊点，点名不能为空或重复。");
                return;
            }
            if (input["points"] != null || input["file_id"] != null)
                throw new ArgumentException("零件和资源请使用 files。");
            if ((input["name"] != null && (input["name"].Type != JTokenType.String || string.IsNullOrWhiteSpace((string)input["name"])))
                || (input["skip_hidden"] != null && input["skip_hidden"].Type != JTokenType.Boolean))
                throw new ArgumentException("name 应为非空名称，skip_hidden 应为布尔值。");
            Files = ReadFiles(input["files"], Tree == DesignerTree.Part);
            _versions = Versions();
            SkipHidden = input.Value<bool?>("skip_hidden") ?? true;
            Name = StructureEngine.Clean((string)input["name"] ?? Path.GetFileNameWithoutExtension(Files[0]));
            if (!Directory.Exists(TxApplication.SystemRootDirectory)) throw new IOException("工程系统库不可访问。");
            Root = Path.GetFullPath(TxApplication.SystemRootDirectory);
            Folder = Tree == DesignerTree.Part
                ? CatiaLibraryDestination.DocumentFolder(CatiaLibraryDestination.DefaultFolder(Root), Files[0])
                : Path.Combine(Root, "TxToolsImports");
        }

        internal (string Project, string Library) Resolve(bool bind)
        {
            if (TxApplication.PlatformType != TxPlatformType.EmServer)
                throw new InvalidOperationException("请打开 Process Designer on eMServer 工程。");
            var doc = TxApplication.ActiveDocument;
            var services = DesignerLibraryImport.Services(doc);
            int session = doc.eMSSessionId;
            var target = DesignerLibraryImport.Resolve(services, session, Tree);
            if (bind) Target = (session, target.ProjectId, target.LibraryId);
            else if (Target != (session, target.ProjectId, target.LibraryId) ||
                (Root != null && !ResourceImportSession.SamePath(Root, TxApplication.SystemRootDirectory)))
                throw new InvalidOperationException("工程、会话或库已改变，需重新预检。");
            return (target.Project.Name, target.Library.Name);
        }

        // Only file conversion and XML generation run on a worker thread.
        internal async Task<DesignerImportPackage> Prepare(CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            if (Points != null) return DesignerXml.BuildMfg(Points);
            if (!_versions.SequenceEqual(Versions())) throw new IOException("来源文件已变化，请重新预检。");
            var progress = new Progress<string>();
            if (Tree == DesignerTree.Resource)
            {
                var models = Files.Select(f => (File: f, Name: Path.GetFileNameWithoutExtension(f))).ToArray();
                return await DesignerCadPackage.BuildResources(models, Name, Root, Folder, cancel, progress,
                    skipHidden: SkipHidden, requireGeometry: true);
            }
            var file = Files[0];
            CatiaImportSource source;
            switch (Path.GetExtension(file).ToLowerInvariant())
            {
                case ".catproduct": source = NativeProductReader.Read(file, cancel); break;
                case ".3dxml": source = ThreeDXmlSource.Read(file, cancel, allowXmlGeometry: true, readVisibility: true); break;
                case ".step":
                case ".stp": source = StepSource.Read(file, cancel, readVisibility: true); break;
                default: throw new InvalidDataException("不支持的零件装配。");
            }
            var draft = source.Root.Copy();
            draft.SkipLevel = true;
            return await DesignerCadPackage.BuildParts(source, draft, Name, Root, Folder, cancel, progress,
                skipHidden: SkipHidden, reduceMesh: true, requireGeometry: true);
        }
    }

    internal sealed class PreviewDesignerImportTool : TxAgentToolBase
    {
        internal readonly Dictionary<string, DesignerImportPlan> Pending = new Dictionary<string, DesignerImportPlan>();
        internal readonly Dictionary<string, DesignerImportReceipt> Receipts = new Dictionary<string, DesignerImportReceipt>();
        public override string Name => "preview_pd_import";
        public override string Description => "PD 只读预检工程、目标库及来源。只传 id 可查目标。提供来源后返回一次性 plan_id，10 分钟内用 apply_pd_import 直接提交。预检不转换几何或验证写权限。";
        public override JObject InputSchema => JObject.Parse(@"{
            'type':'object','additionalProperties':false,'required':['id'],'properties':{
            'id':{'type':'string','enum':['pd_part','pd_resource','pd_weld']},
            'files':{'type':'array','minItems':1,'items':{'type':'string'},'description':'绝对路径。零件一个 CATProduct、3DXML 或 STEP。资源支持批量 JT、STEP、3DXML、CGR、CATPart、CATProduct。'},
            'name':{'type':'string','description':'复合零件或资源名，默认取首个文件名'},
            'skip_hidden':{'type':'boolean','default':true},
            'file_id':{'type':'string','description':'焊点使用本对话 CSV、TSV 或 XLSX 点表，与 points 二选一'},
            'points':{'type':'array','minItems':1,'maxItems':2000,'description':'新增焊点，世界坐标毫米，批内名称唯一','items':{
                'type':'object','additionalProperties':false,'required':['name','xyz_mm'],'properties':{
                'name':{'type':'string'},'xyz_mm':{'type':'array','minItems':3,'maxItems':3,'items':{'type':'number'}}}}}
        }}");

        public override string Execute(JObject input)
        {
            try
            {
                var plan = new DesignerImportPlan();
                string id = GetString(input, "id");
                switch (id)
                {
                    case "pd_part": plan.Tree = DesignerTree.Part; break;
                    case "pd_resource": plan.Tree = DesignerTree.Resource; break;
                    case "pd_weld": plan.Tree = DesignerTree.Mfg; break;
                    default: return "Error: 请选择 pd_part、pd_resource 或 pd_weld。";
                }
                var schema = InputSchema["properties"];
                if (input.Properties().Any(p => schema[p.Name] == null)) return "Error: 未知预检参数。";
                var target = plan.Resolve(true);
                if (input.Count > 1)
                {
                    plan.ReadSource(input);
                    foreach (var expired in Pending.Values.Where(p => p.Expires <= DateTime.UtcNow).ToArray())
                        Pending.Remove(expired.Id);
                    Pending.Add(plan.Id, plan);
                }
                return JsonConvert.SerializeObject(new {
                    id, status = "preview_only", project = target.Project, project_id = plan.Target.Project,
                    library = target.Library, library_id = plan.Target.Library, plan_id = input.Count > 1 ? plan.Id : null,
                    name = plan.Name, folder = plan.Folder, files = plan.Files, skip_hidden = plan.SkipHidden,
                    weld_count = plan.Points?.Length,
                    sample = plan.Points?.Take(5).Select(p => new { name = p.Name, xyz_mm = new[] { p.X, p.Y, p.Z } }),
                    next = input.Count > 1 ? "授权后调用 apply_pd_import，新增对象，不覆盖已有对象。" : "提供导入来源后重新预检。"
                });
            }
            catch (Exception error) { return "Error: " + error.GetBaseException().Message; }
        }
    }

    internal sealed class DesignerImportReceipt
    {
        internal readonly DesignerImportPlan Plan;
        internal readonly DesignerImportSession Session;
        private readonly DesignerImportPackage _package;

        internal DesignerImportReceipt(DesignerImportPlan plan, DesignerImportPackage package)
        {
            Plan = plan;
            _package = package;
            Session = new DesignerImportSession(package, plan.Root, plan.Target);
        }

        internal string Report(string error = null) => JsonConvert.SerializeObject(new {
            plan_id = Plan.Id, project_id = Plan.Target.Project, library_id = Plan.Target.Library,
            library = DesignerLibraryImport.LibraryName(Plan.Tree),
            complete = error == null && Session.Complete, submission_attempted = Session.SubmissionAttempted,
            expected_library_count = _package.Library?.RootIds.Count ?? 0,
            confirmed_library_count = error == null ? Session.ConfirmedCount : null,
            expected_nodes = _package.Structure?.ObjectIds.Count ?? 0,
            structure_roots = _package.Structure?.RootIds,
            confirmed_nodes = error == null ? Session.ConfirmedNodes : null,
            expected_links = _package.InstancePrototypes?.Count ?? 0,
            confirmed_links = error == null ? Session.ConfirmedLinks : null,
            verification = error ?? Session.Summary, warning_count = _package.Warnings.Count,
            warnings = _package.Warnings.Take(5),
            next = error == null && Session.Complete ? null : "只用 pd_import_result 核对原批次，勿重复提交。"
        });
    }

    internal sealed class ApplyDesignerImportTool : TxAgentToolBase
    {
        private readonly PreviewDesignerImportTool _preview;
        internal ApplyDesignerImportTool(PreviewDesignerImportTool preview) { _preview = preview; }
        public override string Name => "apply_pd_import";
        public override bool IsReadOnly => false;
        public override string Description => "授权后直接执行 PD 导入并核对。提交预检的零件、资源或焊点，写系统库及 eMServer。几何转换失败时不提交。complete=false 时只核对，不重复导入。";
        internal static JObject PlanSchema() => JObject.Parse(@"{'type':'object','additionalProperties':false,
            'required':['plan_id'],'properties':{'plan_id':{'type':'string'}}}");
        public override JObject InputSchema => PlanSchema();
        public override string Execute(JObject input) => Execute(input, CancellationToken.None, null);

        internal string Execute(JObject input, CancellationToken cancel, IAgentHost host)
        {
            T OnUi<T>(Func<T> action) => host == null ? action() : host.Invoke(action);
            try
            {
                var plan = OnUi(() =>
                {
                    if (input?.Count != 1 || !_preview.Pending.TryGetValue(GetString(input, "plan_id", ""), out var pending) ||
                        pending.Conversation != AgentContext.CurrentConvId() || DateTime.UtcNow >= pending.Expires)
                        throw new InvalidOperationException("预检计划无效、已使用或已过期。已提交批次请用 pd_import_result。");
                    pending.Resolve(false);
                    _preview.Pending.Remove(pending.Id);
                    return pending;
                });
                var package = Task.Run(() => plan.Prepare(cancel), cancel).GetAwaiter().GetResult();
                return OnUi(() =>
                {
                    cancel.ThrowIfCancellationRequested();
                    if (plan.Conversation != AgentContext.CurrentConvId())
                        throw new InvalidOperationException("对话已切换，未提交 eMServer。");
                    plan.Resolve(false);
                    if (package.Library == null) throw new InvalidOperationException("没有可导入的库对象。");
                    var receipt = new DesignerImportReceipt(plan, package);
                    _preview.Receipts.Add(plan.Id, receipt);
                    try { receipt.Session.Import(); }
                    catch (Exception error)
                    {
                        if (receipt.Session.SubmissionAttempted) return receipt.Report(error.GetBaseException().Message);
                        _preview.Receipts.Remove(plan.Id);
                        throw;
                    }
                    return receipt.Report();
                });
            }
            catch (Exception error) { return "Error: " + error.GetBaseException().Message; }
        }
    }

    internal sealed class DesignerImportResultTool : TxAgentToolBase
    {
        private readonly PreviewDesignerImportTool _preview;
        internal DesignerImportResultTool(PreviewDesignerImportTool preview) { _preview = preview; }
        public override string Name => "pd_import_result";
        public override string Description => "只读重新核对本会话已提交的 PD 批次。按外部 ID 检查库、工程结构和原型关联，不补写、不重提。";
        public override JObject InputSchema => ApplyDesignerImportTool.PlanSchema();
        public override string Execute(JObject input)
        {
            if (input?.Count != 1 || !_preview.Receipts.TryGetValue(GetString(input, "plan_id", ""), out var receipt)
                || receipt.Plan.Conversation != AgentContext.CurrentConvId())
                return "Error: 当前会话没有该批次的提交记录。";
            try { receipt.Session.CheckImport(); return receipt.Report(); }
            catch (Exception error) { return receipt.Report(error.GetBaseException().Message); }
        }
    }
}
