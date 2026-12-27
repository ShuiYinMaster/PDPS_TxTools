using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Tecnomatix.Engineering;
using Tecnomatix.Planning;

namespace TxTools.ProcessDesigner
{
    // Both the dialog and agent confirm library roots before submitting the structure.
    internal sealed class DesignerImportSession
    {
        private readonly DesignerImportPackage _package;
        private readonly string _systemRoot;
        private string LibraryName => DesignerLibraryImport.LibraryName(_package.Tree);
        private (int Session, int Project, int Library) _submittedTo;
        private readonly List<string> _importNotices = new List<string>();
        private bool _libraryConfirmed;

        internal bool Complete { get; private set; }
        internal bool SubmissionAttempted { get; private set; }
        internal int? ConfirmedCount { get; private set; }
        internal int? ConfirmedNodes { get; private set; }
        internal int? ConfirmedLinks { get; private set; }
        internal string Summary { get; private set; }

        internal DesignerImportSession(DesignerImportPackage package, string systemRoot,
            (int Session, int Project, int Library) expected = default)
        {
            _package = package;
            _systemRoot = systemRoot;
            _submittedTo = expected;
        }

        private static ITxPlanningObject PlanningObject(ITxObject value) =>
            value as ITxPlanningObject ?? (value as ITxProcessModelObject)?.PlanningRepresentation;

        internal void Import()
        {
            if ((_package.Library != null && !File.Exists(_package.Library.FilePath)) ||
                (_package.Structure != null && !File.Exists(_package.Structure.FilePath)))
                throw new FileNotFoundException("导入 XML 已丢失，请重新准备。");
            if (_systemRoot != null)
            {
                string currentRoot = TxApplication.SystemRootDirectory;
                if (string.IsNullOrWhiteSpace(currentRoot) || !string.Equals(
                    _systemRoot.TrimEnd('\\', '/'), Path.GetFullPath(currentRoot).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("当前系统库与准备几何时使用的系统库不同，请重新准备导入。");
            }
            var document = TxApplication.ActiveDocument;
            var services = DesignerLibraryImport.Services(document);
            int session = document.eMSSessionId;
            var target = DesignerLibraryImport.Resolve(services, session, _package.Library == null ? (DesignerTree?)null : _package.Tree);
            if (_submittedTo.Project != 0 && _submittedTo != (session, target.ProjectId, target.LibraryId))
                throw new InvalidOperationException("当前工程与本批首次导入的工程不同。请返回原工程后重试。");
            _submittedTo = (session, target.ProjectId, target.LibraryId);
            Complete = false;
            _importNotices.Clear();
            if (_package.Library != null && !_libraryConfirmed)
                Submit(session, target.LibraryId, _package.Library, LibraryName);
            var notes = new List<string>();
            int? libraryCount = ReadLibraryCount(services, target.Library, notes);
            if (_package.Structure != null && _libraryConfirmed)
                Submit(session, target.ProjectId, _package.Structure, "工程结构");
            RecordResult(services, target.Project, libraryCount, notes);
        }

        private void Submit(int session, int targetId, DesignerImportFile file, string destination)
        {
            SubmissionAttempted = true;
            try { DesignerLibraryImport.Import(session, targetId, file.FilePath); }
            catch (Exception error) { _importNotices.Add(destination + " 导入接口返回 " + DesignerLibraryImport.ImportErrorMessage(error)); }
        }

        internal void CheckImport()
        {
            var document = TxApplication.ActiveDocument;
            var services = DesignerLibraryImport.Services(document);
            int session = document.eMSSessionId;
            var target = DesignerLibraryImport.Resolve(services, session, _package.Library == null ? (DesignerTree?)null : _package.Tree);
            if (_submittedTo != (session, target.ProjectId, target.LibraryId))
                throw new InvalidOperationException("请在原导入工程中核对结果。");
            var notes = new List<string>();
            int? libraryCount = ReadLibraryCount(services, target.Library, notes);
            RecordResult(services, target.Project, libraryCount, notes);
        }

        private int? ReadLibraryCount(ITxEmsGlobalServicesProvider services, ITxPlanningObject library, List<string> notes)
        {
            int? count = _package.Library == null ? 0
                : CountRoots(services, library, _package.Library, LibraryName, notes);
            _libraryConfirmed = count == (_package.Library?.RootIds.Count ?? 0);
            return count;
        }

        private static int? CountRoots(ITxEmsGlobalServicesProvider services, ITxPlanningObject target,
            DesignerImportFile file, string destination, List<string> notes)
        {
            try
            {
                RefreshField(services, new[] { target }, "children");
                var children = new HashSet<string>(DesignerLibraryImport.Children(target)
                    .Select(item => item.ProcessModelId?.ExternalId), StringComparer.OrdinalIgnoreCase);
                return file.RootIds.Count(children.Contains);
            }
            catch (Exception error)
            {
                notes.Add(destination + " 下级核对暂不可用。 " + error.GetBaseException().Message);
                return null;
            }
        }

        private static void RefreshField(ITxEmsGlobalServicesProvider services, ITxPlanningObject[] objects, string fieldName)
        {
            var roots = new TxObjectList();
            foreach (var item in objects) roots.Add(item);
            var fields = new TxEmsImportFieldsData { Roots = roots };
            fields.addFieldsToCollect(new ArrayList(objects.Select(item => item.PlanningType).Distinct()
                .Select(type => new TxClassFieldsCollectionData { ClassName = type, FieldNames = new ArrayList { fieldName } }).ToArray()));
            services.ImportOverwriteFields(fields);
        }

        private bool ReadStructure(ITxEmsGlobalServicesProvider services, ITxPlanningObject project, List<string> notes)
        {
            var structure = _package.Structure;
            int? roots = CountRoots(services, project, structure, "工程根节点", notes);
            if (roots.HasValue)
                notes.Add("工程根节点下查到 " + roots + "/" + structure.RootIds.Count + " 个复合对象。");
            if (roots == 0)
            {
                if (!_libraryConfirmed) notes.Add("库中原型核实后才能导入引用这些原型的结构。");
                return false;
            }
            try
            {
                var ids = new ArrayList(structure.ObjectIds.Select(id => new TxProcessModelId(id)).ToArray());
                var expected = new HashSet<string>(structure.ObjectIds, StringComparer.OrdinalIgnoreCase);
                var actual = services.GetObjectsByProcessModelIds(ids).Cast<ITxObject>().Select(PlanningObject)
                    .Where(item => item != null && expected.Contains(item.ProcessModelId?.ExternalId))
                    .ToLookup(item => item.ProcessModelId.ExternalId, StringComparer.OrdinalIgnoreCase);
                var containers = actual.Where(group => !_package.InstancePrototypes.ContainsKey(group.Key))
                    .Select(group => group.First()).ToArray();
                if (containers.Length != 0) RefreshField(services, containers, "children");

                var located = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var pending = new Stack<string>(structure.RootIds);
                while (pending.Count != 0)
                {
                    string id = pending.Pop();
                    var node = actual[id].FirstOrDefault();
                    if (node == null || !located.Add(id) || _package.InstancePrototypes.ContainsKey(id)) continue;
                    foreach (var child in DesignerLibraryImport.Children(node))
                        pending.Push(child.ProcessModelId?.ExternalId);
                }
                int nodes = located.Count;
                ConfirmedNodes = nodes;
                notes.Add("复合对象中查到 " + nodes + "/" + structure.ObjectIds.Count + " 个结构节点（含根节点）。");
                var instances = located.Where(_package.InstancePrototypes.ContainsKey).Select(id => actual[id].First()).ToArray();
                if (_package.InstancePrototypes.Count == 0) return roots == structure.RootIds.Count && nodes == structure.ObjectIds.Count;

                if (instances.Length != 0) RefreshField(services, instances, "prototype");
                int linked = instances.Where(item => string.Equals(
                        PlanningObject(item.GetField("prototype") as ITxObject)?.ProcessModelId?.ExternalId,
                        _package.InstancePrototypes[item.ProcessModelId.ExternalId], StringComparison.OrdinalIgnoreCase))
                    .Select(item => item.ProcessModelId.ExternalId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                ConfirmedLinks = linked;
                notes.Add("已核实 " + linked + "/" + _package.InstancePrototypes.Count + " 个实例的原型关联。");
                return roots == structure.RootIds.Count && nodes == structure.ObjectIds.Count && linked == _package.InstancePrototypes.Count;
            }
            catch (Exception error)
            {
                notes.Add("结构核对暂不可用。 " + error.GetBaseException().Message);
                return false;
            }
        }

        private void RecordResult(ITxEmsGlobalServicesProvider services, ITxPlanningObject project, int? libraryCount, List<string> notes)
        {
            if (_package.Library != null && libraryCount.HasValue)
                notes.Add(LibraryName + " 直接下级查到 " + libraryCount + "/" + _package.Library.RootIds.Count +
                    (_package.Structure == null ? " 个焊点。" : " 个原型。"));
            ConfirmedNodes = ConfirmedLinks = null;
            bool structureConfirmed = _package.Structure == null || ReadStructure(services, project, notes);
            ConfirmedCount = libraryCount;
            Complete = _libraryConfirmed && structureConfirmed;
            string summary = Complete ? "已核实本批导入。" : "导入结果待核实。";
            Summary = string.Join(Environment.NewLine, new[] { summary }.Concat(notes).Concat(_importNotices));
        }

    }
}
