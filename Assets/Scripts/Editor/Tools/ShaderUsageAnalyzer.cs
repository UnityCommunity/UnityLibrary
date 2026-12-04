// Menu: Tools/UnityLibrary/Shader Usage Analyzer
// Lists what shaders your current scene references
// You can whitelist the shaders that you need and then remove and keep on eye for new random shaders later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace UnityLibrary.EditorTools
{
    public sealed class ShaderUsageAnalyzer : EditorWindow
    {
        private enum Scope { ActiveScene, AllOpenScenes, EnabledBuildScenes }
        private enum Filter { SceneObjects, SceneReferences, All, Referenced, DependencyOnly, NotFound, Protected, Missing, EditorOnly, EditorOnlyExclusive }
        private enum PathMode { Disabled, ExcludePaths, IncludePathsOnly }
        private enum WhitelistFilter { All, Whitelisted, NotWhitelisted }
        [Serializable]
        private sealed class WhitelistData
        {
            public List<string> shaders = new List<string>();
        }
        private static string WhitelistPath => Path.Combine(Path.GetDirectoryName(Application.dataPath), "ProjectSettings", "ShaderUsageWhitelist.json");
        private HashSet<string> whitelist = new HashSet<string>(StringComparer.Ordinal);
        private WhitelistFilter whitelistFilter = WhitelistFilter.NotWhitelisted;
        private string whitelistError;

        private enum SearchMode { Everything, ShaderName, ShaderPath, Material, SceneObject }

        private sealed class Reference
        {
            public Object owner;
            public Material material;
            public string location;
            public string property;
            public string kind;
            public bool editorOnly;
        }

        private sealed class Entry
        {
            public Shader shader;
            public string name;
            public string path;
            public readonly List<Reference> refs = new List<Reference>();
            public readonly HashSet<string> keys = new HashSet<string>();
            public bool alwaysIncluded;
            public bool preloaded;
            public bool expanded;
            public bool Protected => alwaysIncluded || preloaded || IsProtected(name, path);
        }

        private readonly Dictionary<EntityId, Entry> entries = new Dictionary<EntityId, Entry>();
        private readonly List<Entry> rows = new List<Entry>();
        private readonly HashSet<string> scannedAssets = new HashSet<string>();
        private readonly HashSet<string> dependencyRoots = new HashSet<string>();
        private Scope scope;
        private Filter filter = Filter.SceneObjects;
        private PathMode pathMode;
        private bool inventory = true;
        private bool showAssetReferences;
        private bool ignoreEditorOnly = true;
        private bool incompleteDependencyScope;
        private bool dependencies = true;
        private bool resources = true;
        private bool inspectSerialized = true;
        private bool showSettings = true;
        private string search = "";
        private SearchMode searchMode = SearchMode.Everything;
        private string includePaths = "Assets/Shaders/\nAssets/MyGame/";
        private string excludePaths = "Packages/com.unity.cloud.gltfast/";
        private Vector2 scroll;
        private string status = "Press Analyze to scan the selected scope.";
        private bool completed;
        private bool includeHidden = true;
        private int errors;

        [MenuItem("Tools/UnityLibrary/Shader Usage Analyzer")]
        private static void Open() => GetWindow<ShaderUsageAnalyzer>("Shader Usage");

        private void OnEnable()
        {
            LoadWhitelist();
            minSize = new Vector2(620, 420);
            includePaths = EditorPrefs.GetString("ShaderUsageAnalyzer.Include", includePaths);
            excludePaths = EditorPrefs.GetString("ShaderUsageAnalyzer.Exclude", excludePaths);
        }

        private static string WhitelistKey(Entry e)
        {
            if (!e.shader) return null;
            if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(e.shader, out string guid, out long localId) &&
                !string.IsNullOrEmpty(guid))
                return "asset:" + guid + ":" + localId;
            return "name:" + e.name;
        }

        private bool IsWhitelisted(Entry e) => e.shader && whitelist.Contains(WhitelistKey(e));

        private void LoadWhitelist()
        {
            try
            {
                var data = File.Exists(WhitelistPath)
                    ? JsonUtility.FromJson<WhitelistData>(File.ReadAllText(WhitelistPath))
                    : new WhitelistData();
                if (data == null || data.shaders == null) throw new IOException("Invalid whitelist JSON.");
                whitelist = new HashSet<string>(data.shaders, StringComparer.Ordinal);
                whitelistError = null;
            }
            catch (Exception ex) { whitelistError = "Cannot load whitelist: " + ex.Message; }
        }

        private void ChangeWhitelist(IEnumerable<Entry> items, bool keep)
        {
            if (!string.IsNullOrEmpty(whitelistError)) return;
            var next = new HashSet<string>(whitelist, StringComparer.Ordinal);
            foreach (Entry e in items)
            {
                string key = WhitelistKey(e);
                if (key == null) continue;
                if (keep) next.Add(key); else next.Remove(key);
            }
            try
            {
                var data = new WhitelistData { shaders = next.OrderBy(x => x, StringComparer.Ordinal).ToList() };
                File.WriteAllText(WhitelistPath, JsonUtility.ToJson(data, true));
                whitelist = next;
                Repaint();
            }
            catch (Exception ex) { whitelistError = "Cannot save whitelist: " + ex.Message; }
        }

        private void OnDisable()
        {
            EditorPrefs.SetString("ShaderUsageAnalyzer.Include", includePaths);
            EditorPrefs.SetString("ShaderUsageAnalyzer.Exclude", excludePaths);
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField("Shader Usage Analyzer", EditorStyles.boldLabel);
            scope = (Scope)EditorGUILayout.EnumPopup("Scene scope", scope);
            showSettings = EditorGUILayout.Foldout(showSettings, "Scan and stripping preview settings", true);
            if (showSettings)
            {
                inventory = EditorGUILayout.ToggleLeft("Inventory project and package shaders", inventory);
                dependencies = EditorGUILayout.ToggleLeft("Scan recursive asset dependencies", dependencies);
                resources = EditorGUILayout.ToggleLeft("Include Resources and preloaded assets", resources);
                inspectSerialized = EditorGUILayout.ToggleLeft("Inspect serialized component references", inspectSerialized);
                includeHidden = EditorGUILayout.ToggleLeft("Protect all Hidden/ shaders", includeHidden);
                pathMode = (PathMode)EditorGUILayout.EnumPopup("Path stripping preview", pathMode);
                if (pathMode == PathMode.IncludePathsOnly)
                {
                    EditorGUILayout.LabelField("Include paths (one per line)");
                    includePaths = EditorGUILayout.TextArea(includePaths, GUILayout.MinHeight(42));
                }
                if (pathMode != PathMode.Disabled)
                {
                    EditorGUILayout.LabelField("Exclude paths (one per line)");
                    excludePaths = EditorGUILayout.TextArea(excludePaths, GUILayout.MinHeight(42));
                }
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Analyze", GUILayout.Height(27))) Analyze();
                using (new EditorGUI.DisabledScope(!completed))
                {
                    if (GUILayout.Button("Export CSV", GUILayout.Height(27))) Export();
                    if (GUILayout.Button("Copy candidate paths", GUILayout.Height(27)))
                        EditorGUIUtility.systemCopyBuffer = string.Join("\n", rows.Where(IsCandidate).Select(e => e.path).Where(p => !string.IsNullOrEmpty(p)).Distinct());
                }
            }
            EditorGUILayout.HelpBox(status, errors > 0 ? MessageType.Warning : MessageType.Info);
            using (new EditorGUILayout.HorizontalScope())
            {
                whitelistFilter = (WhitelistFilter)EditorGUILayout.EnumPopup("Whitelist", whitelistFilter);
                GUILayout.Label(whitelist.Count + " saved", EditorStyles.miniLabel, GUILayout.Width(85));
                if (GUILayout.Button("Reload", GUILayout.Width(65))) LoadWhitelist();
                if (GUILayout.Button("Copy names", GUILayout.Width(90)))
                    EditorGUIUtility.systemCopyBuffer = string.Join("\n", rows.Where(IsWhitelisted).Select(e => e.name).Distinct());
            }
            if (!string.IsNullOrEmpty(whitelistError)) EditorGUILayout.HelpBox(whitelistError, MessageType.Error);
            if (rows.Count == 0) return;
            int referenced = rows.Count(HasRuntimeReference);
            EditorGUILayout.LabelField($"Shaders: {rows.Count}   Scene objects: {rows.Count(e => SceneObjects(e).Length > 0)}   Referenced: {referenced}   Candidates: {rows.Count(IsCandidate)}");
            int conflicts = rows.Count(e => IsCandidate(e) && HasRuntimeReference(e));
            if (conflicts > 0) EditorGUILayout.HelpBox($"Path rules would strip {conflicts} referenced shaders. Review before applying!", MessageType.Error);
            using (new EditorGUILayout.HorizontalScope())
            {
                searchMode = (SearchMode)EditorGUILayout.EnumPopup(searchMode, GUILayout.Width(110));
                search = EditorGUILayout.TextField(search, EditorStyles.toolbarSearchField);
                if (GUILayout.Button("Clear", GUILayout.Width(45)))
                {
                    search = "";
                    GUI.FocusControl(null);
                }
                filter = (Filter)EditorGUILayout.EnumPopup(filter, GUILayout.Width(150));
                if (GUILayout.Button("Expand", GUILayout.Width(65))) foreach (var e in rows.Where(Visible)) e.expanded = true;
                if (GUILayout.Button("Collapse", GUILayout.Width(75))) foreach (var e in rows) e.expanded = false;
            }
            ignoreEditorOnly = EditorGUILayout.ToggleLeft("Ignore EditorOnly objects in runtime results", ignoreEditorOnly);
            showAssetReferences = EditorGUILayout.ToggleLeft("Show asset and dependency references alongside scene objects", showAssetReferences);
            EditorGUILayout.LabelField($"Showing {rows.Count(Visible)} of {rows.Count} shaders", EditorStyles.miniLabel);
            var visibleRows = rows.Where(Visible).ToArray();
            using (new EditorGUILayout.HorizontalScope())
            using (new EditorGUI.DisabledScope(!string.IsNullOrEmpty(whitelistError)))
            {
                if (GUILayout.Button("Whitelist visible") && EditorUtility.DisplayDialog("Whitelist shaders", "Add all visible shaders to the whitelist?", "Add", "Cancel"))
                {
                    ChangeWhitelist(visibleRows, true);
                    GUIUtility.ExitGUI();
                }
                if (GUILayout.Button("Remove visible from whitelist") && EditorUtility.DisplayDialog("Remove whitelist entries", "Remove all visible shaders from the whitelist?", "Remove", "Cancel"))
                {
                    ChangeWhitelist(visibleRows, false);
                    GUIUtility.ExitGUI();
                }
            }
            scroll = EditorGUILayout.BeginScrollView(scroll);
            foreach (var e in visibleRows)
            {
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        string tag = IsWhitelisted(e) ? "Whitelisted" : Protected(e) ? "Protected" : IsCandidate(e) ? (HasRuntimeReference(e) ? "CONFLICT" : "Candidate") : HasRuntimeReference(e) ? "Referenced" : IsEditorOnlyExclusive(e) ? "EditorOnly" : "Not found";
                        var objects = SceneObjects(e);
                        e.expanded = EditorGUILayout.Foldout(e.expanded, $"{e.name} ({objects.Length} objects; {e.refs.Where(r => r.editorOnly && IsSceneObject(r)).Select(r => r.owner).Distinct().Count()} EditorOnly)", true);
                        GUILayout.Label(tag, EditorStyles.miniLabel, GUILayout.Width(75));
                        using (new EditorGUI.DisabledScope(!e.shader || !string.IsNullOrEmpty(whitelistError)))
                        {
                            bool keep = IsWhitelisted(e);
                            if (GUILayout.Button(keep ? "Remove" : "Whitelist", GUILayout.Width(75)))
                            {
                                ChangeWhitelist(new[] { e }, !keep);
                                GUIUtility.ExitGUI();
                            }
                        }
                        using (new EditorGUI.DisabledScope(objects.Length == 0))
                        {
                            if (GUILayout.Button("Select objects", GUILayout.Width(100)))
                            {
                                Selection.objects = objects.Cast<Object>().ToArray();
                                EditorGUIUtility.PingObject(objects[0]);
                            }
                        }
                    }
                    EditorGUILayout.SelectableLabel(e.path ?? "", EditorStyles.miniLabel, GUILayout.Height(17));
                    if (!e.expanded) continue;
                    if (e.alwaysIncluded) EditorGUILayout.LabelField("Graphics Settings: Always Included");
                    if (e.preloaded) EditorGUILayout.LabelField("Preloaded shader or variant collection dependency");
                    var sceneRefs = e.refs.Where(r => IsSceneObject(r) && ShowReference(r)).GroupBy(r => (GameObject)r.owner).OrderBy(g => Hierarchy(g.Key));
                    foreach (var group in sceneRefs)
                    {
                        GameObject go = group.Key;
                        using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                        {
                            using (new EditorGUILayout.HorizontalScope())
                            {
                                EditorGUILayout.LabelField(Hierarchy(go) + (IsEditorOnly(go) ? " [EditorOnly]" : ""), EditorStyles.wordWrappedLabel);
                                if (GUILayout.Button("Ping object", GUILayout.Width(85))) EditorGUIUtility.PingObject(go);
                                if (GUILayout.Button("Select", GUILayout.Width(55))) Selection.activeGameObject = go;
                            }
                            foreach (var materialGroup in group.GroupBy(r => r.material))
                            {
                                Material mat = materialGroup.Key;
                                using (new EditorGUILayout.HorizontalScope())
                                {
                                    EditorGUILayout.LabelField(mat ? mat.name + " | " + AssetDatabase.GetAssetPath(mat) : "Direct shader reference", EditorStyles.wordWrappedMiniLabel);
                                    if (mat && GUILayout.Button("Ping material", GUILayout.Width(95))) EditorGUIUtility.PingObject(mat);
                                    if (mat && GUILayout.Button("Select", GUILayout.Width(55))) Selection.activeObject = mat;
                                }
                                EditorGUILayout.LabelField(string.Join("; ", materialGroup.Select(r => r.property).Distinct()), EditorStyles.wordWrappedMiniLabel);
                            }
                        }
                    }
                    var otherRefs = e.refs.Where(r => !IsSceneObject(r) && ShowReference(r)).ToArray();
                    if (SceneObjects(e).Length == 0) EditorGUILayout.LabelField("No loaded scene object found for this shader.", EditorStyles.wordWrappedMiniLabel);
                    if (showAssetReferences || SceneObjects(e).Length == 0)
                    {
                        if (otherRefs.Length > 0) EditorGUILayout.LabelField("Other references (not scene object usage)", EditorStyles.boldLabel);
                        foreach (var r in otherRefs)
                        {
                            using (new EditorGUILayout.HorizontalScope())
                            {
                                EditorGUILayout.LabelField(r.kind + ": " + r.location + " | " + r.property, EditorStyles.wordWrappedMiniLabel);
                                Object target = r.material ? (Object)r.material : r.owner;
                                if (target && !(target is Shader) && GUILayout.Button(r.material ? "Ping material" : "Ping asset", GUILayout.Width(95))) EditorGUIUtility.PingObject(target);
                            }
                        }
                    }
                }
            }
            EditorGUILayout.EndScrollView();
        }

        private static bool IsSceneObject(Reference r)
        {
            return r.owner is GameObject go && go && go.scene.IsValid() && go.scene.isLoaded && !EditorUtility.IsPersistent(go);
        }

        private GameObject[] SceneObjects(Entry e)
        {
            return e.refs.Where(r => IsSceneObject(r) && ShowReference(r)).Select(r => (GameObject)r.owner).Distinct().ToArray();
        }

        private static bool IsEditorOnly(GameObject go)
        {
            for (Transform t = go ? go.transform : null; t; t = t.parent)
                if (t.CompareTag("EditorOnly")) return true;
            return false;
        }

        private bool ShowReference(Reference r) => !ignoreEditorOnly || !r.editorOnly || filter == Filter.EditorOnly || filter == Filter.EditorOnlyExclusive;
        private bool HasRuntimeReference(Entry e) => e.refs.Any(r => !ignoreEditorOnly || !r.editorOnly);
        private static bool IsEditorOnlyExclusive(Entry e) => e.refs.Any(r => r.editorOnly) && !e.refs.Any(r => !r.editorOnly);

        private bool Visible(Entry e)
        {
            if (whitelistFilter == WhitelistFilter.Whitelisted && !IsWhitelisted(e)) return false;
            if (whitelistFilter == WhitelistFilter.NotWhitelisted && IsWhitelisted(e)) return false;
            if (filter == Filter.EditorOnly && !e.refs.Any(r => r.editorOnly)) return false;
            if (filter == Filter.EditorOnlyExclusive && !IsEditorOnlyExclusive(e)) return false;
            if (filter == Filter.SceneObjects && SceneObjects(e).Length == 0) return false;
            if (filter == Filter.SceneReferences && !e.refs.Any(r => ShowReference(r) && (IsSceneObject(r) || r.kind == "Scene"))) return false;
            if (filter == Filter.DependencyOnly && (e.refs.Count == 0 || e.refs.Any(r => ShowReference(r) && (IsSceneObject(r) || r.kind == "Scene")))) return false;
            if (filter == Filter.Referenced && !HasRuntimeReference(e)) return false;
            if (filter == Filter.NotFound && HasRuntimeReference(e)) return false;
            if (filter == Filter.Protected && !Protected(e)) return false;
            if (filter == Filter.Missing && e.shader && e.name != "Hidden/InternalErrorShader") return false;
            string query = search.Trim();
            if (query.Length == 0) return true;
            bool nameMatch = Contains(e.name, query);
            bool pathMatch = Contains(e.path, query);
            if (searchMode == SearchMode.ShaderName) return nameMatch;
            if (searchMode == SearchMode.ShaderPath) return pathMatch;
            if (searchMode == SearchMode.Everything && (nameMatch || pathMatch)) return true;
            foreach (var r in e.refs)
            {
                if (!ShowReference(r)) continue;
                if ((searchMode == SearchMode.Everything || searchMode == SearchMode.Material) &&
                    r.material && (Contains(r.material.name, query) || Contains(AssetDatabase.GetAssetPath(r.material), query)))
                    return true;
                if ((searchMode == SearchMode.Everything || searchMode == SearchMode.SceneObject) &&
                    IsSceneObject(r) && (Contains(r.owner.name, query) || Contains(r.location, query)))
                    return true;
                if (searchMode == SearchMode.Everything &&
                    (Contains(r.location, query) || Contains(r.property, query) || Contains(r.kind, query)))
                    return true;
            }
            return false;
        }

        private static bool Contains(string a, string b) => a != null && a.IndexOf(b, StringComparison.OrdinalIgnoreCase) >= 0;

        private static bool IsProtected(string name, string path)
        {
            if (string.IsNullOrEmpty(path) || path.StartsWith("Resources/unity_builtin", StringComparison.OrdinalIgnoreCase) || path.StartsWith("Library/unity default", StringComparison.OrdinalIgnoreCase)) return true;
            string[] names = { "Universal Render Pipeline/", "Nature/", "Terrain/", "TextMeshPro/", "UI/", "Sprites/", "Skybox/" };
            string[] packages = { "Packages/com.unity.render-pipelines.universal/", "Packages/com.unity.render-pipelines.core/", "Packages/com.unity.ugui/", "Packages/com.unity.textmeshpro/" };
            return names.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)) || packages.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase));
        }

        private bool Protected(Entry e) => IsWhitelisted(e) || e.Protected || (includeHidden && e.name.StartsWith("Hidden/", StringComparison.OrdinalIgnoreCase));

        private static bool Matches(string path, string rules)
        {
            if (string.IsNullOrEmpty(path)) return false;
            foreach (string line in rules.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string p = line.Trim().Replace('\\', '/').TrimEnd('/');
                if (p.Length > 0 && (path.Equals(p, StringComparison.OrdinalIgnoreCase) || path.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase))) return true;
            }
            return false;
        }

        private bool IsCandidate(Entry e)
        {
            if (Protected(e) || !e.shader) return false;
            if (!completed) return false;
            if (pathMode == PathMode.Disabled) return !HasRuntimeReference(e) && !incompleteDependencyScope;
            if (Matches(e.path, excludePaths)) return true;
            return pathMode == PathMode.IncludePathsOnly && !Matches(e.path, includePaths);
        }

        private Entry Get(Shader shader)
        {
            EntityId id = shader ? shader.GetEntityId() : default(EntityId);
            if (!entries.TryGetValue(id, out Entry e))
            {
                e = new Entry { shader = shader, name = shader ? shader.name : "Missing shader", path = shader ? AssetDatabase.GetAssetPath(shader) : "" };
                entries.Add(id, e);
            }
            return e;
        }

        private void Add(Shader shader, Material mat, Object owner, string location, string property, string kind)
        {
            Entry e = Get(shader);
            string key = (owner ? owner.GetEntityId().ToString() : "null") + "|" + (mat ? mat.GetEntityId().ToString() : "null") + "|" + location + "|" + property + "|" + kind;
            if (!e.keys.Add(key)) return;
            e.refs.Add(new Reference { owner = owner, material = mat, location = location, property = property, kind = kind, editorOnly = owner is GameObject go && IsEditorOnly(go) });
        }

        private void AddMaterial(Material mat, Object owner, string location, string property, string kind)
        {
            if (mat)
            {
                Add(mat.shader, mat, owner, location, property, kind);
                if (owner is GameObject go && !IsEditorOnly(go)) Root(mat);
            }
        }

        private static string Hierarchy(GameObject go)
        {
            string result = go.name;
            Transform t = go.transform.parent;
            while (t) { result = t.name + "/" + result; t = t.parent; }
            return go.scene.name + ": " + result;
        }

        private void Root(Object obj)
        {
            if (!obj) return;
            string path = AssetDatabase.GetAssetPath(obj);
            if (!string.IsNullOrEmpty(path)) dependencyRoots.Add(path);
        }

        private void ScanScene(Scene scene)
        {
            if (!scene.IsValid() || !scene.isLoaded) return;
            // Do not use the whole loaded scene as a dependency root: it includes EditorOnly objects.
            if (!inspectSerialized || !dependencies) incompleteDependencyScope = true;
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                foreach (Component c in root.GetComponentsInChildren<Component>(true))
                {
                    if (!c) continue;
                    string location = Hierarchy(c.gameObject);
                    if (c is Renderer renderer)
                    {
                        Material[] mats = renderer.sharedMaterials;
                        for (int i = 0; i < mats.Length; i++)
                            AddMaterial(mats[i], c.gameObject, location, c.GetType().Name + " material " + i, "Scene");
                    }
                    if (c is Terrain terrain) AddMaterial(terrain.materialTemplate, c.gameObject, location, "Terrain material", "Scene");
                    if (c is Graphic graphic) AddMaterial(graphic.material, c.gameObject, location, "UI material", "Scene");
                    if (!inspectSerialized) continue;
                    try
                    {
                        using (var so = new SerializedObject(c))
                        {
                            SerializedProperty p = so.GetIterator();
                            while (p.Next(true))
                            {
                                if (p.propertyType != SerializedPropertyType.ObjectReference) continue;
                                Object obj = p.objectReferenceValue;
                                if (!obj) continue;
                                if (obj is Material mat) AddMaterial(mat, c.gameObject, location, c.GetType().Name + "." + p.propertyPath, "Serialized");
                                else if (obj is Shader shader) Add(shader, null, c.gameObject, location, c.GetType().Name + "." + p.propertyPath, "Serialized");
                                if (dependencies && !IsEditorOnly(c.gameObject) &&
                                    p.propertyPath != "m_CorrespondingSourceObject" &&
                                    p.propertyPath != "m_PrefabInstance" &&
                                    p.propertyPath != "m_PrefabAsset" &&
                                    (!(obj is GameObject) && !(obj is Component) || EditorUtility.IsPersistent(obj))) Root(obj);
                            }
                        }
                    }
                    catch (Exception ex) { errors++; Debug.LogWarning("Shader analyzer: " + location + ": " + ex.Message); }
                }
            }
            // RenderSettings belongs to the active scene; other saved scenes are covered by dependencies.
            if (scene == SceneManager.GetActiveScene())
            {
                AddMaterial(RenderSettings.skybox, null, scene.name, "RenderSettings.skybox", "Scene");
                Root(RenderSettings.skybox);
            }
            else
            {
                // Other scenes have scene-level settings not available through RenderSettings.
                incompleteDependencyScope = true;
                if (!string.IsNullOrEmpty(scene.path)) dependencyRoots.Add(scene.path);
            }
        }

        private void ScanAsset(string path, string kind)
        {
            if (string.IsNullOrEmpty(path) || path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) || AssetDatabase.IsValidFolder(path)) return;
            if (!scannedAssets.Add(kind + "|" + path)) return;
            Type t = AssetDatabase.GetMainAssetTypeAtPath(path);
            bool shaderPath = path.EndsWith(".shader", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".shadergraph", StringComparison.OrdinalIgnoreCase);
            if (t == typeof(Shader) || shaderPath)
            {
                Shader s = AssetDatabase.LoadAssetAtPath<Shader>(path);
                if (s) Add(s, null, s, path, "Shader dependency", kind);
                return;
            }
            if (t == typeof(Material))
            {
                Material mat = AssetDatabase.LoadAssetAtPath<Material>(path);
                AddMaterial(mat, mat, path, "Material asset", kind);
                return;
            }
            // Model and scripted importer assets can contain embedded materials.
            AssetImporter importer = AssetImporter.GetAtPath(path);
            if (!(importer is ModelImporter) && !(importer is UnityEditor.AssetImporters.ScriptedImporter) && !path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase)) return;
            foreach (Object obj in AssetDatabase.LoadAllAssetsAtPath(path))
            {
                if (obj is Material mat) AddMaterial(mat, mat, path, "Embedded material", kind);
                else if (obj is Shader shader) Add(shader, null, shader, path, "Embedded shader", kind);
            }
        }

        private void Analyze()
        {
            entries.Clear(); rows.Clear(); scannedAssets.Clear(); dependencyRoots.Clear(); errors = 0; completed = false; incompleteDependencyScope = false;
            bool cancelled = false;
            try
            {
                if (scope == Scope.ActiveScene) ScanScene(SceneManager.GetActiveScene());
                else if (scope == Scope.AllOpenScenes)
                {
                    for (int i = 0; i < SceneManager.sceneCount; i++) ScanScene(SceneManager.GetSceneAt(i));
                }
                else
                {
                    foreach (var item in EditorBuildSettings.scenes)
                    {
                        if (!item.enabled) continue;
                        Scene scene = SceneManager.GetSceneByPath(item.path);
                        if (scene.IsValid() && scene.isLoaded) ScanScene(scene);
                        else
                        {
                            // Do not open scenes or execute their edit-mode scripts.
                            dependencyRoots.Add(item.path);
                            incompleteDependencyScope = true;
                        }
                    }
                }
                // Include pipeline assets and their renderer feature dependencies.
                Root(GraphicsSettings.defaultRenderPipeline);
                Root(GraphicsSettings.currentRenderPipeline);
                for (int i = 0; i < QualitySettings.names.Length; i++) Root(QualitySettings.GetRenderPipelineAssetAt(i));
                foreach (Object settings in AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/GraphicsSettings.asset"))
                {
                    if (!settings) continue;
                    using (var serialized = new SerializedObject(settings))
                    {
                        var shaders = serialized.FindProperty("m_AlwaysIncludedShaders");
                        if (shaders == null || !shaders.isArray) continue;
                        for (int i = 0; i < shaders.arraySize; i++)
                            if (shaders.GetArrayElementAtIndex(i).objectReferenceValue is Shader s) Get(s).alwaysIncluded = true;
                        var collections = serialized.FindProperty("m_PreloadedShaders");
                        if (collections == null || !collections.isArray) continue;
                        for (int i = 0; i < collections.arraySize; i++)
                        {
                            Object collection = collections.GetArrayElementAtIndex(i).objectReferenceValue;
                            if (!collection) continue;
                            Root(collection);
                            foreach (string dep in AssetDatabase.GetDependencies(AssetDatabase.GetAssetPath(collection), true))
                            {
                                if (dep.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)) continue;
                                Shader shader = AssetDatabase.LoadAssetAtPath<Shader>(dep);
                                if (shader) Get(shader).preloaded = true;
                            }
                        }
                    }
                }
                if (resources)
                {
                    foreach (Object obj in PlayerSettings.GetPreloadedAssets())
                    {
                        if (!obj) continue;
                        Root(obj);
                        if (obj is Shader s) Get(s).preloaded = true;
                        if (obj is Material mat) AddMaterial(mat, mat, AssetDatabase.GetAssetPath(mat), "Preloaded material", "Preloaded");
                        string path = AssetDatabase.GetAssetPath(obj);
                        if (string.IsNullOrEmpty(path)) continue;
                        foreach (string dep in AssetDatabase.GetDependencies(path, true))
                        {
                            if (dep.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)) continue;
                            Shader shader = AssetDatabase.LoadAssetAtPath<Shader>(dep);
                            if (shader) Get(shader).preloaded = true;
                        }
                    }
                    foreach (string path in AssetDatabase.GetAllAssetPaths())
                        if (Contains(path, "/Resources/") && !Contains(path, "/Editor/") && !AssetDatabase.IsValidFolder(path)) dependencyRoots.Add(path);
                }
                if (dependencies || scope == Scope.EnabledBuildScenes)
                {
                    string[] paths = AssetDatabase.GetDependencies(dependencyRoots.ToArray(), true);
                    for (int i = 0; i < paths.Length; i++)
                    {
                        if (i % 50 == 0 && EditorUtility.DisplayCancelableProgressBar("Shader Usage", "Dependencies: " + paths[i], (float)i / Math.Max(1, paths.Length))) { cancelled = true; break; }
                        try { ScanAsset(paths[i], "Dependency"); }
                        catch (Exception ex) { errors++; Debug.LogWarning("Shader analyzer: " + paths[i] + ": " + ex.Message); }
                    }
                }
                if (inventory && !cancelled)
                {
                    string[] paths = AssetDatabase.GetAllAssetPaths();
                    for (int i = 0; i < paths.Length; i++)
                    {
                        string path = paths[i];
                        if (i % 100 == 0 && EditorUtility.DisplayCancelableProgressBar("Shader Usage", "Shader inventory", (float)i / Math.Max(1, paths.Length))) { cancelled = true; break; }
                        if (!path.EndsWith(".shader", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".shadergraph", StringComparison.OrdinalIgnoreCase)) continue;
                        Shader s = AssetDatabase.LoadAssetAtPath<Shader>(path);
                        if (s) Get(s);
                    }
                }
            }
            catch (Exception ex) { errors++; Debug.LogException(ex); }
            finally { EditorUtility.ClearProgressBar(); }
            rows.AddRange(entries.Values.OrderBy(e => e.name, StringComparer.OrdinalIgnoreCase));
            completed = !cancelled && errors == 0;
            foreach (var e in rows) e.expanded = SceneObjects(e).Length > 0 && SceneObjects(e).Length <= 5;
            status = cancelled ? "Scan cancelled. Results are incomplete; export disabled." : errors > 0 ? "Scan encountered " + errors + " errors. Results are incomplete; see Console." : "Scan complete. Not found means no reference detected, not guaranteed unused. Closed build scenes use saved asset dependencies only. No stripping is applied.";
            if (incompleteDependencyScope) status += " Some scene dependencies are conservative or incomplete; automatic unused candidates disabled.";
            else status += " Loaded scene dependency roots exclude EditorOnly objects; scene-level and indirect asset references may still be incomplete.";
            Repaint();
        }

        private static string Csv(string s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";
        private void Export()
        {
            string path = EditorUtility.SaveFilePanel("Export shader report", "", "ShaderUsage.csv", "csv");
            if (string.IsNullOrEmpty(path)) return;
            using (var writer = new StreamWriter(path))
            {
                writer.WriteLine("Shader,Shader path,Whitelisted,Protected,Strip candidate,Reference kind,EditorOnly,Location,Property,Material,Material path");
                foreach (Entry e in rows)
                {
                    string prefix = Csv(e.name) + "," + Csv(e.path) + "," + IsWhitelisted(e) + "," + Protected(e) + "," + IsCandidate(e) + ",";
                    if (e.refs.Count == 0) writer.WriteLine(prefix + ",,,,,");
                    foreach (Reference r in e.refs) writer.WriteLine(prefix + Csv(r.kind) + "," + r.editorOnly + "," + Csv(r.location) + "," + Csv(r.property) + "," + Csv(r.material ? r.material.name : "") + "," + Csv(r.material ? AssetDatabase.GetAssetPath(r.material) : ""));
                }
            }
            Debug.Log("Shader usage report exported to " + path);
        }
    }
}
