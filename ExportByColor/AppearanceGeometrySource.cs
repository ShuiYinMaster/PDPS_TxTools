using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Tecnomatix.Engineering;

namespace TxTools.ExportByColor
{
    internal static class AppearanceGeometrySource
    {
        internal sealed class RestoreException : InvalidOperationException
        {
            internal RestoreException(string message, Exception inner) : base(message, inner) { }
        }
        internal static bool IsAppearance(ITxObject value)
        {
            return value is ITxPartAppearance || value is ITxSkidAppearance;
        }

        internal static string Key(ITxObject value)
        {
            if (!value.IsValid()) throw new InvalidOperationException("PS 对象已失效，无法读取标识");
            try { if (!string.IsNullOrEmpty(value.Id)) return "id:" + value.Id; } catch { }
            return "ref:" + RuntimeHelpers.GetHashCode(value);
        }

        internal sealed class GeometryInstance
        {
            internal readonly ITxGeometry Geometry;
            internal readonly string InstanceKey;
            private readonly string geometryKey;
            private readonly ITxLocatableObject appearance;
            internal ITxObject Appearance => appearance;
            private readonly ITxLocatableObject source;

            internal GeometryInstance(ITxGeometry geometry, string instanceKey,
                ITxLocatableObject appearance = null, ITxLocatableObject source = null)
            {
                Geometry = geometry;
                InstanceKey = instanceKey;
                geometryKey = appearance == null ? instanceKey : Key(geometry);
                this.appearance = appearance;
                this.source = source;
            }

            internal GeometryInstance Resolve(Func<string, ITxObject> lookup)
            {
                var current = GeometryEntityLoader.Resolve(Geometry, geometryKey, lookup) as ITxGeometry;
                if (current == null || (appearance != null && (!appearance.IsValid() || !source.IsValid())))
                    throw new InvalidOperationException("几何或外观关联已失效：" + InstanceKey);
                return ReferenceEquals(current, Geometry) ? this :
                    new GeometryInstance(current, InstanceKey, appearance, source);
            }

            internal TxTransformation WorldLocation
            {
                get
                {
                    var located = Geometry as ITxLocatableObject;
                    if (located == null) throw new InvalidOperationException("三角面几何没有可读取的绝对位置");
                    var world = located.AbsoluteLocation;
                    if (appearance == null) return world;
                    // Remove the source root's WORLD pose, retaining geometry-to-part offsets.
                    return MapToAppearance(appearance.AbsoluteLocation, source.AbsoluteLocation, world);
                }
            }
        }

        internal static TxTransformation MapToAppearance(TxTransformation appearanceWorld,
            TxTransformation sourceWorld, TxTransformation geometryWorld)
        {
            if (appearanceWorld == null || sourceWorld == null || geometryWorld == null)
                throw new InvalidOperationException("外观、关联零件或子几何的世界矩阵为空");
            return TxTransformation.Multiply(appearanceWorld,
                TxTransformation.Multiply(sourceWorld.Inverse, geometryWorld));
        }

        // Keep this scope alive through Approximation/Points/Primitives reads.
        // All calls, including Dispose, run on the PS synchronization context.
        internal sealed class ReadScope : IDisposable
        {
            private sealed class VisibilityState
            {
                internal string Key;
                internal TxDisplayableObjectVisibility State;
            }

            private sealed class VisibilityChange
            {
                internal Func<ITxObject> ResolveRoot;
                internal TxDisplayableObjectVisibility State;
                internal List<VisibilityState> Descendants;
            }

            private sealed class LevelChange
            {
                internal ITxObject Owner;
                internal string Key;
            }

            private readonly List<VisibilityChange> changes = new List<VisibilityChange>();
            private readonly HashSet<string> captured = new HashSet<string>();
            private readonly HashSet<string> hiddenBeforeLoad = new HashSet<string>();
            private readonly HashSet<TxLibraryStorage> loaded = new HashSet<TxLibraryStorage>();
            private readonly List<LevelChange> levelChanges = new List<LevelChange>();
            private readonly Action<string> log;
            private bool disposed;
            private readonly bool strictLevels;
            private readonly Action ensureDocument;
            private readonly Func<string, ITxObject> lookup;

            internal ReadScope(Action<string> log, bool strictLevels = false, Action ensureDocument = null,
                Func<string, ITxObject> lookup = null)
            {
                this.log = log;
                this.strictLevels = strictLevels;
                this.ensureDocument = ensureDocument;
                this.lookup = lookup;
            }

            internal bool HasLevelChanges => levelChanges.Count != 0;
            // Export follows scene visibility. Other consumers may explicitly
            // request complete resource geometry, including hidden templates.
            internal bool VisibleOnly { get; set; }
            internal int HiddenCount { get; private set; }

            internal bool SkipHidden(ITxObject node)
            {
                if (!VisibleOnly || node == null) return false;
                bool wasHidden = hiddenBeforeLoad.Count != 0 && hiddenBeforeLoad.Contains(Key(node));
                if (!wasHidden && (!(node is ITxDisplayableObject display) ||
                    display.Visibility != TxDisplayableObjectVisibility.None)) return false;
                HiddenCount++;
                return true;
            }

            // A link proxy combines all its descendants into one mesh. A
            // partial link cannot be filtered once that mesh is requested.
            internal bool CanUseAggregate(ITxObject node)
                => !VisibleOnly || !(node is ITxDisplayableObject display) ||
                    display.Visibility != TxDisplayableObjectVisibility.Partial;

            internal ITxObject Resolve(ITxObject node, string key)
            {
                ensureDocument?.Invoke();
                return GeometryEntityLoader.Resolve(node, key, lookup);
            }

            internal ITxObject Load(ITxObject node)
            {
                if (disposed) throw new ObjectDisposedException(nameof(ReadScope));
                ensureDocument?.Invoke();
                if (!(node is ITxStorable)) return node;
                var key = Key(node);
                GeometryEntityLoader.Load(node, loaded, log, owner =>
                {
                    ensureDocument?.Invoke();
                    // Detailed reload can replace the wrappers and reset a
                    // partially displayed assembly to All. Save IDs first.
                    if (VisibleOnly && !captured.Contains(key) && owner is ITxDisplayableObject display &&
                        display.Visibility == TxDisplayableObjectVisibility.Partial)
                        CaptureSource(owner, () => Resolve(owner, key));
                    // A failed Reload can still have changed the representation.
                    levelChanges.Add(new LevelChange { Owner = owner, Key = key });
                }, strictLevels);
                return Resolve(node, key);
            }

            internal List<GeometryInstance> Collect(ITxObject appearanceObject)
            {
                if (disposed) throw new ObjectDisposedException("ReadScope");
                ensureDocument?.Invoke();
                if (!IsAppearance(appearanceObject)) throw new ArgumentException("对象不是零件或滑橇外观");
                if (SkipHidden(appearanceObject)) return new List<GeometryInstance>();
                var partAppearance = appearanceObject as ITxPartAppearance;
                var origin = partAppearance != null ? partAppearance.OriginPart : ((ITxSkidAppearance)appearanceObject).OriginSkid;
                if (origin == null) throw new InvalidOperationException("外观没有关联零件：" + appearanceObject.Name);
                var sourceObject = origin.EngineeringRepresentation;
                if (sourceObject == null || IsAppearance(sourceObject))
                    throw new InvalidOperationException("外观关联零件没有有效的实体表示：" + appearanceObject.Name);
                var appearance = appearanceObject as ITxLocatableObject;
                if (appearance == null || !(sourceObject is ITxLocatableObject))
                    throw new InvalidOperationException("外观或关联零件没有可读取的世界位置：" + appearanceObject.Name);

                var sourceKey = Key(sourceObject);
                CaptureSource(sourceObject, () => origin.EngineeringRepresentation);
                var geometry = new List<GeometryInstance>();
                int skipped = HiddenCount;
                CollectNode(sourceObject, geometry, new HashSet<string>(), sourceRoot: true);
                sourceObject = Resolve(sourceObject, sourceKey);
                var source = (ITxLocatableObject)sourceObject;
                if (!appearanceObject.IsValid()) throw new InvalidOperationException("重载后外观已失效");
                if (geometry.Count == 0 && HiddenCount == skipped)
                    throw new InvalidOperationException("关联零件显示并加载实体级后仍未提供三角面几何：" + appearanceObject.Name);
                var result = new List<GeometryInstance>();
                string prefix = "appearance:" + Key(appearanceObject) + "/";
                foreach (var item in geometry)
                    result.Add(new GeometryInstance(item.Resolve(lookup).Geometry, prefix + item.InstanceKey, appearance, source));
                if (log != null) log("[外观关联] " + appearanceObject.Name + " → " + sourceObject.Name +
                    "；应用 外观世界矩阵 × 零件世界矩阵逆 × 子几何世界矩阵");
                return result;
            }

            // Read ordinary resource trees through the same load/display/restore scope as appearances.
            internal List<GeometryInstance> CollectResource(ITxObject root, Func<ITxObject> resolveRoot)
            {
                if (disposed) throw new ObjectDisposedException("ReadScope");
                if (root == null) throw new ArgumentNullException(nameof(root));
                CaptureSource(root, resolveRoot ?? (() => root));
                var result = new List<GeometryInstance>();
                CollectResourceNode(root, result, new HashSet<string>());
                return result;
            }

            private void CollectResourceNode(ITxObject node, List<GeometryInstance> result, HashSet<string> seen)
            {
                RuntimeHelpers.EnsureSufficientExecutionStack();
                if (node == null || !seen.Add(Key(node)) || SkipHidden(node)) return;
                if (IsAppearance(node)) { result.AddRange(Collect(node)); return; }
                if (!VisibleOnly) EnsureVisible(node);
                node = Load(node);
                if (SkipHidden(node)) return;
                if (!VisibleOnly) EnsureVisible(node);
                var geometry = node as ITxGeometry;
                if (geometry != null && !(node is TxKinematicLink))
                {
                    result.Add(new GeometryInstance(geometry, Key(node)));
                    return;
                }
                var children = Children(node);
                foreach (ITxObject child in children) CollectResourceNode(child, result, seen);
                if (geometry != null && children.Count == 0 && CanUseAggregate(node)) result.Add(new GeometryInstance(geometry, Key(node)));
            }

            private void CaptureSource(ITxObject node, Func<ITxObject> resolveRoot)
            {
                var displayable = node as ITxDisplayableObject;
                if (displayable == null || captured.Contains(Key(node))) return;
                var state = displayable.Visibility;
                var change = new VisibilityChange { ResolveRoot = resolveRoot, State = state };
                if (state == TxDisplayableObjectVisibility.Partial)
                {
                    // Display() affects descendants: preserve the mixed state before changing it.
                    change.Descendants = new List<VisibilityState>();
                    SnapshotChildren(node, change.Descendants, new HashSet<string>());
                    if (VisibleOnly)
                        foreach (var item in change.Descendants)
                            if (item.State == TxDisplayableObjectVisibility.None) hiddenBeforeLoad.Add(item.Key);
                    if (change.Descendants.Count == 0)
                        throw new InvalidOperationException("无法保存关联零件的部分显示状态：" + node.Name);
                }
                changes.Add(change); // Save before Display() or Reload() can change the scene.
                captured.Add(Key(node));
            }

            private void EnsureVisible(ITxObject node)
            {
                ensureDocument?.Invoke();
                var displayable = node as ITxDisplayableObject;
                if (displayable == null) return;
                var state = displayable.Visibility;
                if (state == TxDisplayableObjectVisibility.All || state == TxDisplayableObjectVisibility.CannotBeDisplayed) return;
                if (VisibleOnly && state == TxDisplayableObjectVisibility.Partial) return;
                displayable.Display();
                if (log != null) log("[临时显示关联零件] " + node.Name + "；原状态=" + state);
            }

            private void SnapshotChildren(ITxObject node, List<VisibilityState> result, HashSet<string> seen)
            {
                RuntimeHelpers.EnsureSufficientExecutionStack();
                if (node == null || !seen.Add(Key(node))) return;
                foreach (ITxObject child in Children(node))
                {
                    if (child == null || seen.Contains(Key(child))) continue;
                    var displayable = child as ITxDisplayableObject;
                    if (displayable != null)
                    {
                        var state = displayable.Visibility;
                        result.Add(new VisibilityState { Key = Key(child), State = state });
                        if (VisibleOnly && state == TxDisplayableObjectVisibility.None) continue;
                    }
                    SnapshotChildren(child, result, seen);
                }
            }

            private void CollectNode(ITxObject node, List<GeometryInstance> result, HashSet<string> seen, bool sourceRoot = false)
            {
                RuntimeHelpers.EnsureSufficientExecutionStack();
                if (node == null || !seen.Add(Key(node))) return;
                // A visible occurrence may use a fully blanked master part.
                // Only the master itself may need to be shown for that occurrence.
                if (!sourceRoot && SkipHidden(node)) return;
                if (!VisibleOnly || sourceRoot) EnsureVisible(node);
                if (node is ITxStorable)
                {
                    node = Load(node);
                    // Reload can reset visibility and replace children.
                    if (!sourceRoot && SkipHidden(node)) return;
                    if (!VisibleOnly || sourceRoot) EnsureVisible(node);
                }
                var geometry = node as ITxGeometry;
                if (geometry != null && !(node is TxKinematicLink))
                {
                    result.Add(new GeometryInstance(geometry, Key(node)));
                    return;
                }
                var children = Children(node);
                foreach (ITxObject child in children) CollectNode(child, result, seen);
                if (geometry != null && children.Count == 0 && CanUseAggregate(node)) result.Add(new GeometryInstance(geometry, Key(node)));
            }

            private TxObjectList Children(ITxObject node)
            {
                var collection = node as ITxObjectCollection;
                if (collection == null) return new TxObjectList();
                TxObjectList children = null;
                Exception directError = null;
                try { children = collection.GetDirectDescendants(new TxNoTypeFilter()); }
                catch (Exception ex) { directError = ex; }
                if (children == null || children.Count == 0)
                {
                    try { children = collection.GetAllDescendants(new TxNoTypeFilter()); }
                    catch (Exception ex)
                    {
                        throw new InvalidOperationException("关联零件子树读取失败：" + node.Name,
                            directError == null ? ex : new AggregateException(directError, ex));
                    }
                }
                return children ?? new TxObjectList();
            }

            private void IndexDisplayableChildren(ITxObject node, Dictionary<string, ITxDisplayableObject> result,
                HashSet<string> seen)
            {
                RuntimeHelpers.EnsureSufficientExecutionStack();
                if (node == null || !seen.Add(Key(node))) return;
                foreach (ITxObject child in Children(node))
                {
                    if (child == null) continue;
                    var displayable = child as ITxDisplayableObject;
                    if (displayable != null) result[Key(child)] = displayable;
                    if (VisibleOnly && hiddenBeforeLoad.Contains(Key(child))) continue;
                    IndexDisplayableChildren(child, result, seen);
                }
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                var failures = new List<Exception>();
                Action<Action> restore = action => { try { ensureDocument?.Invoke(); action(); ensureDocument?.Invoke(); } catch (Exception ex) { failures.Add(ex); } };
                // Restore nested representation levels before parents, then reacquire
                // visibility objects by identity. Reload invalidates old geometry wrappers.
                for (int i = levelChanges.Count - 1; i >= 0; i--)
                {
                    var level = levelChanges[i];
                    restore(() => GeometryEntityLoader.RestoreUnited(
                        GeometryEntityLoader.Resolve(level.Owner, level.Key, lookup), level.Key));
                }
                for (int i = changes.Count - 1; i >= 0; i--)
                {
                    var change = changes[i];
                    restore(() =>
                    {
                        var node = change.ResolveRoot();
                        var root = node as ITxDisplayableObject;
                        if (root == null || !node.IsValid()) throw new InvalidOperationException("无法重新获取关联零件的显示对象");
                        if (change.State == TxDisplayableObjectVisibility.All)
                        {
                            if (root.Visibility != TxDisplayableObjectVisibility.All) root.Display();
                        }
                        else if (change.State == TxDisplayableObjectVisibility.None)
                        {
                            if (root.Visibility != TxDisplayableObjectVisibility.None) root.Blank();
                        }
                        else if (change.Descendants != null)
                        {
                            var current = new Dictionary<string, ITxDisplayableObject>();
                            restore(() => IndexDisplayableChildren(node, current, new HashSet<string>()));
                            // A visible-only read never expands a partial tree with
                            // Display(). Restore only changed items after a reload.
                            if (!VisibleOnly) restore(() => root.Blank());
                            foreach (var item in change.Descendants)
                            {
                                ITxDisplayableObject target;
                                if (!current.TryGetValue(item.Key, out target))
                                {
                                    if (item.State == TxDisplayableObjectVisibility.All)
                                        failures.Add(new InvalidOperationException("重载后未找到原可见子对象：" + item.Key));
                                    continue;
                                }
                                if (item.State == TxDisplayableObjectVisibility.All)
                                    restore(() => { if (!VisibleOnly || target.Visibility != item.State) target.Display(); });
                                else if (item.State == TxDisplayableObjectVisibility.None)
                                    restore(() => { if (!VisibleOnly || target.Visibility != item.State) target.Blank(); });
                            }
                        }
                    });
                }
                if (failures.Count > 0)
                    throw new RestoreException("未能完全恢复几何读取前的加载级别或显示状态", new AggregateException(failures));
            }
        }
    }
}
