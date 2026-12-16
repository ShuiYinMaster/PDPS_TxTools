using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.DataTypes;
using TxTools.Common;
using TxTools.WeldGunDefiner.Core;

namespace TxTools.LinkageKinematics
{
    // Read PS directly. Device joint names are display data, never identifiers for writes.
    internal sealed class ExistingKinematics
    {
        private readonly ITxKinematicsModellable _target;
        private readonly List<TxJoint> _joints;
        private readonly List<TxKinematicLink> _links;
        private readonly string _revision;
        internal string Revision => _revision;
        private readonly int _poses;

        internal ExistingKinematics(ITxKinematicsModellable target)
        {
            _target = target;
            _joints = target.Joints.Cast<TxJoint>().ToList();
            _links = target.Links.Cast<TxKinematicLink>().ToList();
            _poses = target is ITxDevice device ? device.PoseList.Count : 0;
            _revision = JsonConvert.SerializeObject(new {
                target.Id, target.Name, poses = _poses,
                links = _links.Select(l => new { l.Id, l.Name, bodies = RprrBuilder.ReadLinkBodies(l).Select(o => o.Id).OrderBy(id => id) }),
                joints = _joints.Select(j => new {
                    j.Id, j.Name, j.Type, parent = j.ParentLink?.Id, child = j.ChildLink?.Id,
                    j.KinematicsFunction, j.IsDependent, j.IsLocked, j.IsPositionCoupled, j.CurrentValue, j.LowerSoftLimit, j.UpperSoftLimit,
                    axis = Axis(j),
                    hard = j.HardLimits?.GetType().Name, low = (j.HardLimits as TxJointConstantHardLimits)?.LowerLimit,
                    high = (j.HardLimits as TxJointConstantHardLimits)?.UpperLimit
                })
            });
        }

        private void Check(ITxKinematicsModellable target)
        {
            if (!_target.Equals(target) || !target.IsOpenForKinematicsModeling ||
                new ExistingKinematics(target)._revision != _revision)
                throw new InvalidOperationException("设备运动学或姿态已变化，请重新读取后再操作。");
        }

        internal string Summary => $"{_target.Name} · {_links.Count} 个 Link · {_joints.Count} 个关节 · {_poses} 个姿态";

        private static double[] Axis(TxJoint joint)
        {
            try
            {
                var axis = joint.Axis;
                var a = axis.FromPoint;
                var b = axis.ToPoint;
                return new[] { a.X, a.Y, a.Z, b.X, b.Y, b.Z };
            }
            catch (Exception) { return null; }
        }

        internal static object CaptureSketch(ITxKinematicsModellable target)
        {
            var drivers = target is ITxDevice device
                ? new HashSet<string>(device.DrivingJoints.Cast<ITxObject>().Select(j => j.Id)) : null;
            return new {
                target.Name,
                links = target.Links.Cast<TxKinematicLink>().Select(l => new {
                    l.Id, l.Name, count = RprrBuilder.ReadLinkBodies(l).Count(o => o is ITxGeometry || o is ITxComponent)
                }).ToArray(),
                joints = target.Joints.Cast<TxJoint>().Select(j => new {
                    j.Id, j.Name, type = j.Type.ToString(), parent = j.ParentLink?.Id, child = j.ChildLink?.Id,
                    drive = !j.IsDependent, formula = j.IsDependent ? j.KinematicsFunction : "驱动",
                    value = j.CurrentValue, low = j.LowerSoftLimit, high = j.UpperSoftLimit,
                    enabled = !j.IsDependent && !j.IsLocked && !j.IsPositionCoupled &&
                        (drivers == null || drivers.Contains(j.Id)),
                    axis = Axis(j)
                }).ToArray()
            };
        }

        internal bool ConfirmReplacement(IWin32Window owner, LinkagePlan plan)
        {
            Check(_target);
            CheckRemovable();
            string text = Summary + Environment.NewLine +
                "原关节 · " + string.Join("、", _joints.Take(10).Select(j => j.Name)) +
                (_joints.Count > 10 ? " …" : "") + Environment.NewLine +
                $"将解除旧几何绑定，移除原关节、从动公式和空 Link，然后创建 {plan.Links.Count} 个 Link、{plan.Joints.Count} 个关节。" +
                Environment.NewLine + "当前设备位置将作为新机构的零位。未分配几何归入 base_link。" +
                Environment.NewLine + "原姿态、外部引用及设备专用配置可能失效。失败时可能需要在 PS 中按 Ctrl+Z 撤销本批操作。" +
                Environment.NewLine + "确认清理并重建此设备？";
            return MessageBox.Show(owner, text, "确认替换已有运动学", MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        private void CheckRemovable()
        {
            var linkIds = new HashSet<string>(_links.Select(l => l.Id));
            if (_joints.Any(j => !linkIds.Contains(j.ParentLink?.Id) || !linkIds.Contains(j.ChildLink?.Id)))
                throw new InvalidOperationException("有关节引用目标之外的 Link，已停止清理。");
            if (_joints.Count > 0 && !_joints.Any(j => j.CanBeDeleted))
                throw new InvalidOperationException("PS 不允许删除现有关节，未解除几何绑定。");
            if (_joints.Count == 0 && _links.Count > 0 && _links.All(l => l.Count == 0 && l.Elements.Count == 0 && !l.CanBeDeleted))
                throw new InvalidOperationException("PS 不允许删除当前空 Link。");
        }

        internal void DetachAndRemove(ITxKinematicsModellable target, SceneUndoScope undo)
        {
            undo.EnsureDocument();
            Check(target);
            CheckRemovable();
            if (!(target is ITxObjectCollection owner)) throw new InvalidOperationException("目标无法回收 Link 内的几何。");
            var children = _links.SelectMany(l => l.GetDirectDescendants(new TxTypeFilter(typeof(ITxObject))).Cast<ITxObject>())
                .Where(o => !(o is TxKinematicLink) && !(o is TxJoint))
                .Select(o => new { Item = o, World = (o as ITxLocatableObject)?.AbsoluteLocation }).ToList();
            var bodies = _links.SelectMany(RprrBuilder.ReadLinkBodies)
                .Where(o => !(o is TxJoint) && !(o is TxKinematicLink)).GroupBy(o => o.Id)
                .Select(g => new { Item = g.First(), World = (g.First() as ITxLocatableObject)?.AbsoluteLocation }).ToList();
            if (bodies.Any(body => !PsSdkHelper.IsDescendantOf(body.Item, target)))
                throw new InvalidOperationException("Link 引用了目标设备外的对象，已停止清理。");
            if (children.Any(child => child.Item is ITxDevice))
                throw new InvalidOperationException("Link 中包含子设备，请先检查设备层级。");
            foreach (var child in children)
            {
                undo.EnsureDocument();
                owner.AddObject(child.Item);
                if (child.World != null) ((ITxLocatableObject)child.Item).AbsoluteLocation = child.World;
            }
            foreach (var link in _links)
            {
                undo.EnsureDocument();
                var elements = link.Elements;
                if (elements.Count > 0) link.RemoveElements(elements);
            }
            foreach (var body in bodies)
            {
                undo.EnsureDocument();
                if (!body.Item.IsValid()) throw new InvalidOperationException("解除绑定后对象失效，停止清理。");
                if (body.World == null) continue;
                var item = (ITxLocatableObject)body.Item;
                if (!LinkageBuilder.SameLocation(body.World, item.AbsoluteLocation))
                    item.AbsoluteLocation = body.World;
                if (!LinkageBuilder.SameLocation(body.World, item.AbsoluteLocation))
                    throw new InvalidOperationException("无法保持原几何位置 · " + body.Item.Name);
            }
            foreach (var joint in _joints)
            {
                undo.EnsureDocument();
                if (!string.IsNullOrWhiteSpace(joint.KinematicsFunction)) joint.KinematicsFunction = string.Empty;
            }
            var joints = _joints.ToList();
            while (joints.Count > 0)
            {
                undo.EnsureDocument();
                var leaf = joints.FirstOrDefault(j => j.CanBeDeleted && !joints.Any(k => k.ParentLink.Equals(j.ChildLink)))
                    ?? joints.FirstOrDefault(j => j.CanBeDeleted);
                if (leaf == null) throw new InvalidOperationException("PS 不允许删除剩余关节。");
                joints.Remove(leaf);
                leaf.Delete();
            }
            if (target.Joints.Count != 0) throw new InvalidOperationException("关节未完全清理。");
            var links = _links.ToList();
            while (links.Count > 0)
            {
                undo.EnsureDocument();
                var leaf = links.FirstOrDefault(l => l.Count == 0 && l.Elements.Count == 0 && l.CanBeDeleted);
                if (leaf == null) throw new InvalidOperationException("剩余 Link 尚有内容或不可删除，已停止。");
                links.Remove(leaf);
                leaf.Delete();
            }
            LinkageBuilder.RequireEmpty(target);
        }

        private static double Factor(TxJoint joint) => joint.Type == TxJoint.TxJointType.Revolute ? 180 / Math.PI : 1;
        private static string Number(double v) => v.ToString("G12", CultureInfo.CurrentCulture);
        private static double Read(DataGridViewRow row, int column, double original, double factor)
        {
            string text = Convert.ToString(row.Cells[column].Value);
            if (text == Number(original * factor)) return original;
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out double value) ||
                double.IsInfinity(value) || double.IsNaN(value))
                throw new InvalidOperationException(row.Cells[0].Value + " 的限位必须为有效数值。");
            return value / factor;
        }

        internal JArray Edit(IWin32Window owner, JArray draft)
        {
            var staged = new JArray();
            using (var dialog = new Form { Text = "编辑已有运动学 · " + Summary, Font = FormUiKit.BaseFont,
                StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(960, 440),
                MinimumSize = new Size(680, 340), Padding = new Padding(10), ShowInTaskbar = false })
            {
                var table = new DataGridView { Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
                    RowHeadersVisible = false, BackgroundColor = FormUiKit.CardBack, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                    EditMode = DataGridViewEditMode.EditOnEnter, AllowUserToResizeRows = false };
                foreach (var caption in new[] { "关节", "单位", "当前值", "软下限", "软上限", "硬下限", "硬上限", "父 → 子 Link", "从动公式" })
                {
                    var column = table.Columns[table.Columns.Add("c" + table.Columns.Count, caption)];
                    column.SortMode = DataGridViewColumnSortMode.NotSortable;
                    if (column.Index == 8) ((DataGridViewTextBoxColumn)column).MaxInputLength = 150000;
                    column.MinimumWidth = column.Index == 1 ? 48 : 76;
                    column.FillWeight = column.Index >= 7 ? 195 : column.Index == 1 ? 50 : 90;
                }
                var drivers = _target is ITxDevice d ? new HashSet<string>(d.DrivingJoints.Cast<ITxObject>().Select(j => j.Id)) : null;
                foreach (var j in _joints)
                {
                    var hard = j.HardLimits as TxJointConstantHardLimits;
                    bool rotation = j.Type == TxJoint.TxJointType.Revolute;
                    bool linear = j.Type == TxJoint.TxJointType.Prismatic;
                    bool editable = (rotation || linear) && !j.IsDependent && !j.IsLocked && !j.IsPositionCoupled &&
                        (drivers == null || drivers.Contains(j.Id)) && (hard != null || j.HardLimits is TxJointNoneHardLimits);
                    double k = Factor(j);
                    var row = table.Rows[table.Rows.Add(j.Name, rotation ? "°" : linear ? "mm" : "—", Number(j.CurrentValue*k),
                        Number(j.LowerSoftLimit*k), Number(j.UpperSoftLimit*k),
                        hard == null ? (j.HardLimits is TxJointNoneHardLimits ? "无" : "可变") : Number(hard.LowerLimit*k),
                        hard == null ? "—" : Number(hard.UpperLimit*k), j.ParentLink?.Name + " → " + j.ChildLink?.Name, j.KinematicsFunction)];
                    row.Tag = j;
                    foreach (DataGridViewCell cell in row.Cells)
                    {
                        int i = cell.ColumnIndex;
                        cell.ReadOnly = !(editable && (i == 3 || i == 4 || (hard != null && (i == 5 || i == 6))) ||
                            i == 8 && j.IsDependent && !j.IsLocked && !j.IsPositionCoupled && !string.IsNullOrWhiteSpace(j.KinematicsFunction));
                        cell.Style.BackColor = cell.ReadOnly ? SystemColors.Control : SystemColors.Window;
                    }
                }
                var hint = new Label { Dock = DockStyle.Top, Height = 42,
                    Text = "白色单元格可编辑，灰色只读。软限位须包含当前值，并位于硬限位内。旋转限位用度，公式仍用 PS 原生语法和单位。\r\n只写入修改项。已有姿态不会自动重算，应用前请核对行程与公式。" };
                var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 38, FlowDirection = FlowDirection.RightToLeft };
                var originals = table.Rows.Cast<DataGridViewRow>().ToDictionary(r => r, r =>
                    r.Cells.Cast<DataGridViewCell>().Select(cell => cell.Value).ToArray());
                var cancel = FormUiKit.MkFuncButton("取消", FormUiKit.Theme.BtnSecondary);
                var apply = FormUiKit.MkFuncButton("暂存并返回", FormUiKit.Theme.BtnPrimary);
                var restore = FormUiKit.MkFuncButton("还原本行", FormUiKit.Theme.BtnSecondary);
                var takeHigh = FormUiKit.MkFuncButton("当前值作上限", FormUiKit.Theme.BtnSecondary);
                var takeLow = FormUiKit.MkFuncButton("当前值作下限", FormUiKit.Theme.BtnSecondary);
                void UpdateTools()
                {
                    restore.Enabled = table.CurrentRow != null;
                    takeLow.Enabled = takeHigh.Enabled = table.CurrentRow?.Cells[3].ReadOnly == false;
                }
                void Take(int index)
                {
                    if (table.EndEdit() && table.CurrentRow is DataGridViewRow row && !row.Cells[index].ReadOnly)
                        row.Cells[index].Value = row.Cells[2].Value;
                }
                takeLow.Click += (s, e) => Take(3);
                takeHigh.Click += (s, e) => Take(4);
                restore.Click += (s, e) =>
                {
                    table.CancelEdit();
                    var row = table.CurrentRow;
                    if (row != null) row.SetValues(originals[row]);
                };
                table.CurrentCellChanged += (s, e) => UpdateTools();
                table.CellValueChanged += (s, e) =>
                {
                    if (e.RowIndex < 0 || e.ColumnIndex < 0) return;
                    var row = table.Rows[e.RowIndex];
                    var cell = row.Cells[e.ColumnIndex];
                    if (!cell.ReadOnly) cell.Style.BackColor = Equals(cell.Value, originals[row][cell.ColumnIndex])
                        ? SystemColors.Window : Color.FromArgb(218, 242, 236);
                };
                if (draft != null && draft.Count > 0)
                {
                    var rows = table.Rows.Cast<DataGridViewRow>().ToDictionary(r => ((TxJoint)r.Tag).Id);
                    int applied = 0;
                    foreach (var change in draft.OfType<JObject>())
                    {
                        if (!rows.TryGetValue((string)change["id"], out var row)) continue;
                        if (change["formula"] != null && !row.Cells[8].ReadOnly)
                            row.Cells[8].Value = (string)change["formula"];
                        else if (change["low"] != null && !row.Cells[3].ReadOnly)
                        {
                            row.Cells[3].Value = Number((double)change["low"]);
                            row.Cells[4].Value = Number((double)change["high"]);
                            if (change["min"] != null && !row.Cells[5].ReadOnly)
                            {
                                row.Cells[5].Value = Number((double)change["min"]);
                                row.Cells[6].Value = Number((double)change["max"]);
                            }
                        }
                        else continue;
                        if (++applied == 1) dialog.Shown += (s, e) => table.FirstDisplayedScrollingRowIndex = row.Index;
                    }
                    hint.Text = $"已带入草图修改 {applied}/{draft.Count} 项，请核对高亮的限位和公式。未带入的项目不会写入。";
                }
                UpdateTools();
                cancel.DialogResult = DialogResult.Cancel;
                dialog.CancelButton = cancel;
                actions.Controls.AddRange(new Control[] { cancel, apply, restore, takeHigh, takeLow });
                dialog.Controls.AddRange(new Control[] { table, hint, actions });
                apply.Click += (s, e) =>
                {
                    try
                    {
                        if (!table.EndEdit()) return;
                        Check(_target);
                        staged.Clear();
                        foreach (DataGridViewRow row in table.Rows) Stage(row, staged);
                        PrepareChanges(staged);
                        dialog.DialogResult = DialogResult.OK;
                    }
                    catch (Exception ex) { MessageBox.Show(dialog, ex.Message, "未暂存修改"); }
                };
                return dialog.ShowDialog(owner) == DialogResult.OK ? staged : null;
            }
        }

        private static void Stage(DataGridViewRow row, JArray changes)
        {
            var j = (TxJoint)row.Tag;
            if (!row.Cells[8].ReadOnly)
            {
                var formula = Convert.ToString(row.Cells[8].Value);
                if (formula == j.KinematicsFunction) return;
                if (string.IsNullOrWhiteSpace(formula)) throw new InvalidOperationException(j.Name + " 不能清空从动公式。");
                changes.Add(new JObject { ["id"] = j.Id, ["formula"] = formula });
                return;
            }
            if (row.Cells[3].ReadOnly) return;
            double k = Factor(j);
            double lo = Read(row, 3, j.LowerSoftLimit, k), hi = Read(row, 4, j.UpperSoftLimit, k);
            var hard = j.HardLimits as TxJointConstantHardLimits;
            double min = hard == null ? double.NegativeInfinity : Read(row, 5, hard.LowerLimit, k);
            double max = hard == null ? double.PositiveInfinity : Read(row, 6, hard.UpperLimit, k);
            bool updateHard = hard != null && (min != hard.LowerLimit || max != hard.UpperLimit);
            if (!updateHard && lo == j.LowerSoftLimit && hi == j.UpperSoftLimit) return;
            var edit = new JObject { ["id"] = j.Id, ["low"] = lo*k, ["high"] = hi*k };
            if (updateHard) { edit["min"] = min*k; edit["max"] = max*k; }
            changes.Add(edit);
        }

        internal List<Action> PrepareChanges(JArray edits)
        {
            var changes = new List<Action>();
            var byId = _joints.ToDictionary(j => j.Id);
            var drivers = _target is ITxDevice device ? new HashSet<string>(device.DrivingJoints.Cast<ITxObject>().Select(o => o.Id)) : null;
            foreach (var edit in edits.OfType<JObject>())
            {
                if (!byId.TryGetValue((string)edit["id"], out var j) || j.IsLocked || j.IsPositionCoupled)
                    throw new InvalidOperationException("关节失效、被锁定或存在位置耦合，请重新载入。");
                if (edit["formula"] != null)
                {
                    string formula = (string)edit["formula"];
                    if (!j.IsDependent || string.IsNullOrWhiteSpace(formula))
                        throw new InvalidOperationException(j.Name + " 从动公式无效。");
                    if (formula != j.KinematicsFunction)
                        changes.Add(() => {
                            j.KinematicsFunction = formula;
                            if (!j.IsDependent || string.IsNullOrWhiteSpace(j.KinematicsFunction))
                                throw new InvalidOperationException(j.Name + " 从动公式未生效。");
                        });
                }
                else
                {
                    if (j.IsDependent || drivers != null && !drivers.Contains(j.Id) ||
                        !(j.HardLimits is TxJointConstantHardLimits || j.HardLimits is TxJointNoneHardLimits))
                        throw new InvalidOperationException(j.Name + " 无法修改驱动限位。");
                    QueueLimits(j, edit, changes);
                }
            }
            return changes;
        }

        private static void QueueLimits(TxJoint j, JObject edit, List<Action> changes)
        {
            double k = Factor(j);
            double lo = (double)edit["low"]/k, hi = (double)edit["high"]/k;
            var hard = j.HardLimits as TxJointConstantHardLimits;
            bool updateHard = hard != null && edit["min"] != null;
            double min = updateHard ? (double)edit["min"]/k : hard?.LowerLimit ?? double.NegativeInfinity;
            double max = updateHard ? (double)edit["max"]/k : hard?.UpperLimit ?? double.PositiveInfinity;
            if (Math.Abs(lo-j.LowerSoftLimit)<1e-10) lo = j.LowerSoftLimit;
            if (Math.Abs(hi-j.UpperSoftLimit)<1e-10) hi = j.UpperSoftLimit;
            if (!(min <= lo && lo < hi && hi <= max && lo <= j.CurrentValue && j.CurrentValue <= hi))
                throw new InvalidOperationException(j.Name + " 请检查软硬限位顺序和当前值。");
            changes.Add(() => {
                if (updateHard) j.HardLimits = new TxJointConstantHardLimits(Math.Min(min, hard.LowerLimit), Math.Max(max, hard.UpperLimit));
                j.LowerSoftLimit = lo;
                j.UpperSoftLimit = hi;
                if (updateHard) j.HardLimits = new TxJointConstantHardLimits(min, max);
                var result = j.HardLimits as TxJointConstantHardLimits;
                if (Math.Abs(j.LowerSoftLimit-lo) > 1e-6 || Math.Abs(j.UpperSoftLimit-hi) > 1e-6 ||
                    hard != null && (result == null || Math.Abs(result.LowerLimit-min) > 1e-6 || Math.Abs(result.UpperLimit-max) > 1e-6))
                    throw new InvalidOperationException(j.Name + " 限位回读不一致。");
            });
        }
    }
}
