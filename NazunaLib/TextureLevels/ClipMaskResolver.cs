using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using RimWorld;
using UnityEngine;
using Verse;

namespace NareisLib
{
    // 裁剪遮罩：一个被裁层可以同时被多张遮罩裁剪（取交集），最多 MaxClipMasks 张。
    // 遮罩贴图加载只能在主线程，worker 线程只读缓存、未命中排队。
    // 有静态的 Shader 字段，必须让静态构造在主线程跑；
    // 否则第一次访问可能发生在并行预渲染的 worker 线程上。
    [StaticConstructorOnStartup]
    public static class ClipMaskResolver
    {
        static ClipMaskResolver()
        {
            // 主线程预取 shader，避免首次解析落在 worker 线程。
            ShaderDef def = DefDatabase<ShaderDef>.GetNamed(ShaderDefName, false);
            if (def != null)
                clipShader = def.Shader;
        }

        public const string ShaderDefName = "NareisClipMask";
        public const string ClipParamsName = "_ClipParams";

        // shader 里的采样器槽位数（_ClipMask0..3）。超过这个数量的遮罩会先合成为一张。
        public const int MaxClipMasks = 4;
        // 选择阶段的上限，防止异常配置导致遍历出几百张。
        public const int MaxMaskCandidates = 16;
        // 合成纹理的缓存上限（每张约 1MB RGBA32）。
        private const int MaxComposedTextures = 32;

        public static readonly string[] ClipMaskTexNames = new string[]
        {
            "_ClipMask0",
            "_ClipMask1",
            "_ClipMask2",
            "_ClipMask3",
        };

        private static Shader clipShader;
        private static bool missingShaderWarned;

        // 渲染树重建计数：换衣服会重建/移动节点，节点上缓存的遮罩选择结果必须作废。
        private static int treeVersion;
        public static int TreeVersion { get { return treeVersion; } }

        private static readonly object maskTextureLock = new object();
        private static readonly Dictionary<string, Texture2D> maskTextureCache = new Dictionary<string, Texture2D>();
        private static readonly List<string> pendingMaskTextures = new List<string>();
        private static readonly object pendingTreeLock = new object();
        private static readonly List<PawnRenderTree> pendingTreePreloads = new List<PawnRenderTree>();
        private static readonly HashSet<string> debugLoggedTags = new HashSet<string>();

        private static readonly object maskedMaterialLock = new object();
        private static readonly Dictionary<string, Material> maskedMaterialCache = new Dictionary<string, Material>();

        // 多张遮罩合成一张纹理（主线程、缓存、LRU）。
        private static readonly object composedLock = new object();
        private static readonly Dictionary<string, ComposedEntry> composedCache = new Dictionary<string, ComposedEntry>();
        private static int composedUseCounter;

        private sealed class ComposedEntry
        {
            public Texture2D Texture;
            public int LastUse;
        }

        // 1.7 的 ShaderDef 是 GLSL 程序的注册表，取不到就说明 mod 没带 Shaders/ + Defs/。
        public static Shader ClipShader
        {
            get
            {
                if (clipShader != null)
                    return clipShader;
                ShaderDef def = DefDatabase<ShaderDef>.GetNamed(ShaderDefName, false);
                if (def != null)
                    clipShader = def.Shader;
                return clipShader;
            }
        }

        // 作为遮罩提供者的层：自己照常绘制，另外提供一张裁剪用的黑白图。
        public static bool IsMaskProvider(this TextureLevels level)
        {
            return level != null && level.hasClippingMask && !level.toClippingTags.NullOrEmpty();
        }

        // 需要换用裁剪 shader 的层。
        public static bool WantsClipShader(this TextureLevels level)
        {
            return level != null && level.canBeClipped && !string.IsNullOrEmpty(level.clippingTag);
        }

        public static void WarnMissingShaderOnce()
        {
            if (missingShaderWarned)
                return;
            missingShaderWarned = true;
            Log.Warning("[NareisLib] 没有找到 ShaderDef \"" + ShaderDefName + "\"，裁剪遮罩功能不可用。" +
                "请确认 Mods/NareisLib/1.7 下有 Shaders/NareisClipMask.frag.glsl 和 Defs/NareisLib_ClipMask.xml。");
        }

        // ===================== 主线程资源加载 =====================

        private static bool TryGetCachedMaskTexture(string path, out Texture2D tex)
        {
            lock (maskTextureLock)
                return maskTextureCache.TryGetValue(path, out tex);
        }

        private static void QueueMaskTexture(string path)
        {
            lock (maskTextureLock)
            {
                if (!pendingMaskTextures.Contains(path))
                    pendingMaskTextures.Add(path);
            }
        }

        // 主线程调用：把 worker 线程排队过来的路径真正加载进来。
        public static void FlushPendingMaskTextures()
        {
            if (!UnityData.IsInMainThread)
                return;

            // 先在主线程补跑 worker 上排队的树预读（SetupDynamicNodes 可能在 worker 线程执行）。
            PawnRenderTree[] trees = null;
            lock (pendingTreeLock)
            {
                if (pendingTreePreloads.Count > 0)
                {
                    trees = pendingTreePreloads.ToArray();
                    pendingTreePreloads.Clear();
                }
            }
            if (trees != null)
            {
                treeVersion++;
                for (int i = 0; i < trees.Length; i++)
                {
                    PawnRenderTree t = trees[i];
                    if (t != null && t.rootNode != null)
                        PreloadForNode(t.rootNode, t.pawn);
                }
            }

            string[] paths;
            lock (maskTextureLock)
            {
                if (pendingMaskTextures.Count == 0)
                    return;
                paths = pendingMaskTextures.ToArray();
                pendingMaskTextures.Clear();
            }
            for (int i = 0; i < paths.Length; i++)
                LoadMaskTextureNow(paths[i]);
        }

        // 只能在主线程调用。
        private static Texture2D LoadMaskTextureNow(string path)
        {
            Texture2D tex = ContentFinder<Texture2D>.Get(path, false);
            lock (maskTextureLock)
                maskTextureCache[path] = tex;
            return tex;
        }

        // 渲染树重建（主线程）时调用：把这个 pawn 当前会用到的那组遮罩变体先读进缓存。
        public static void PreloadForTree(PawnRenderTree tree)
        {
            if (tree == null || tree.rootNode == null)
                return;
            if (!UnityData.IsInMainThread)
            {
                // 树重建也可能发生在 worker 线程：排队交给主线程的 FlushPendingMaskTextures 处理。
                lock (pendingTreeLock)
                {
                    if (!pendingTreePreloads.Contains(tree))
                        pendingTreePreloads.Add(tree);
                }
                return;
            }
            treeVersion++;
            PreloadForNode(tree.rootNode, tree.pawn);
        }

        private static void PreloadForNode(PawnRenderNode node, Pawn pawn)
        {
            if (node == null)
                return;
            TextureLevelsToNode tl = node as TextureLevelsToNode;
            if (tl != null && tl.textureLevels != null && tl.textureLevels.IsMaskProvider())
                PreloadForLevelAndPawn(tl.textureLevels, pawn);

            if (node.children != null)
            {
                for (int i = 0; i < node.children.Length; i++)
                    PreloadForNode(node.children[i], pawn);
            }
        }

        private static void PreloadForLevelAndPawn(TextureLevels level, Pawn pawn)
        {
            if (level == null || pawn == null || string.IsNullOrEmpty(level.clippingMaskPath))
                return;

            string b = level.clippingMaskPath;
            List<string> suffixes = BuildVariantSuffixes(level, pawn);
            for (int i = 0; i < suffixes.Count; i++)
            {
                PreloadPath(b + suffixes[i] + "_south");
                PreloadPath(b + suffixes[i] + "_east");
                PreloadPath(b + suffixes[i] + "_north");
                PreloadPath(b + suffixes[i] + "_west");
                PreloadPath(b + suffixes[i]);
            }
        }

        // 加载期（主线程）预读遮罩图的常见变体，避免第一帧/第一张肖像赶不上。
        public static void PreloadMaskTexturesOf(TextureLevels level)
        {
            if (level == null || !level.hasClippingMask || string.IsNullOrEmpty(level.clippingMaskPath))
                return;
            if (!UnityData.IsInMainThread)
                return;

            string b = level.clippingMaskPath;
            string[] dirs = new string[] { "_south", "_east", "_north", "_west", "" };
            string[] variantHeads = level.hasGender
                ? new string[] { "", "_Male", "_Female" }
                : new string[] { "" };

            for (int v = 0; v < variantHeads.Length; v++)
            {
                for (int d = 0; d < dirs.Length; d++)
                    PreloadPath(b + variantHeads[v] + dirs[d]);
            }

            if (level.hasRotting)
                PreloadPath(b + "_Rotting");
            if (level.hasDessicated)
                PreloadPath(b + "_Dessicated");
        }

        private static void PreloadPath(string path)
        {
            Texture2D cached;
            if (TryGetCachedMaskTexture(path, out cached))
                return;
            LoadMaskTextureNow(path);
        }

        // ===================== 每帧应用 =====================

        // 每帧由 ClipMaskSubWorker 调用。
        public static void Apply(TextureLevelsToNode node, Material material, PawnDrawParms parms, ref MaterialPropertyBlock block)
        {
            if (node == null)
                return;
            TextureLevels level = node.textureLevels;
            if (level == null || !level.usingClipShader)
                return;

            if (block == null)
                block = new MaterialPropertyBlock();

            FlushPendingMaskTextures();
            bool wasPending = node.clipMaskTexturesPending;
            List<Texture> masks = GetMaskTextures(node, parms);

            // 并行预渲染那一帧因为贴图没加载完而拿到的结果不完整；主线程这里补全后，
            // 让肖像重画并让绘制请求的材质重算（DrawNow 路径只认材质，缓存下来的旧材质不会自己更新）。
            if (wasPending && !node.clipMaskTexturesPending)
            {
                if (parms.pawn != null)
                    PortraitsCache.SetDirty(parms.pawn);
                node.requestRecache = true;
            }

            if (masks.Count == 0)
            {
                DebugLogNoMask(level, parms);
                block.SetVector(ClipParamsName, Vector4.zero);
                return;
            }

            // 超过采样器槽位时，先把多张遮罩合成一张，shader 只采一次。
            Texture composed = null;
            int count;
            if (masks.Count > MaxClipMasks)
            {
                bool hadComposed = node.clipMaskComposed != null;
                composed = GetComposedMask(node, masks);
                // 合成纹理第一次可用时，材质那一帧还是旧的（最多 4 张），让肖像重画一次。
                if (!hadComposed && composed != null && parms.pawn != null)
                    PortraitsCache.SetDirty(parms.pawn);
                count = composed != null ? 1 : MaxClipMasks;
            }
            else
            {
                count = masks.Count;
            }

            if (composed != null)
            {
                block.SetTexture(ClipMaskTexNames[0], composed);
            }
            else
            {
                for (int i = 0; i < count; i++)
                    block.SetTexture(ClipMaskTexNames[i], masks[i]);
            }

            block.SetVector(ClipParamsName, new Vector4(BorderUv(level, material), count, 0f, 0f));
        }

        // 取当前帧要用的全部遮罩贴图（按选择顺序）。
        // 缓存校验全部用字段比较，不建字符串：每帧每个节点调用两次，避免 GC。
        public static List<Texture> GetMaskTextures(TextureLevelsToNode node, PawnDrawParms parms)
        {
            List<TextureLevelsToNode> maskNodes = GetMaskNodes(node, parms);
            if (maskNodes.Count == 0)
            {
                node.clipMaskTexturesPending = false;
                if (!ReferenceEquals(node.clipMaskTextures, EmptyTextures))
                    node.clipMaskTextures = EmptyTextures;
                return EmptyTextures;
            }

            Pawn pawn = parms.pawn;
            RotDrawMode mode = RotDrawMode.Fresh;
            string body = null;
            string head = null;
            Gender gender = Gender.None;
            if (pawn != null)
            {
                gender = pawn.gender;
                if (pawn.Drawer != null && pawn.Drawer.renderer != null)
                    mode = pawn.Drawer.renderer.CurRotDrawMode;
                if (pawn.story != null)
                {
                    if (pawn.story.bodyType != null)
                        body = pawn.story.bodyType.defName;
                    if (pawn.story.headType != null)
                        head = pawn.story.headType.defName;
                }
            }

            if (node.clipMaskTexturesValid
                && node.clipMaskTexturesFacing == parms.facing
                && node.clipMaskTexturesVersion == treeVersion
                && node.clipMaskRotMode == mode
                && node.clipMaskGender == gender
                && string.Equals(node.clipMaskBodyType, body)
                && string.Equals(node.clipMaskHeadType, head))
                return node.clipMaskTextures;

            List<Texture> textures = new List<Texture>(maskNodes.Count);
            bool anyPending = false;
            for (int i = 0; i < maskNodes.Count; i++)
            {
                bool pending;
                Texture tex = ResolveMaskTexture(maskNodes[i].textureLevels, parms.facing, gender, body, head, mode, out pending);
                if (pending)
                    anyPending = true;
                if (tex != null)
                    textures.Add(tex);
            }

            node.clipMaskTextures = textures;
            // worker 线程没命中缓存时结果不完整（贴图已排队），不能当成最终结果缓存；
            // 否则主线程 Flush 之后还会命中这个空缓存，表现为“第一次转向不裁剪”。
            node.clipMaskTexturesValid = !anyPending;
            node.clipMaskTexturesPending = anyPending;
            node.clipMaskTexturesFacing = parms.facing;
            node.clipMaskTexturesVersion = treeVersion;
            node.clipMaskRotMode = mode;
            node.clipMaskGender = gender;
            node.clipMaskBodyType = body;
            node.clipMaskHeadType = head;
            return textures;
        }

        private static readonly List<Texture> EmptyTextures = new List<Texture>();

        // 供不走节点树的绘制（展示架）使用：给定被裁层与遮罩贴图列表，返回带遮罩的材质。
        // 超过采样器槽位时会自动合成一张；结果走全局材质缓存。
        public static Material GetMaskedMaterial(Material baseMat, TextureLevels clippedLevel, List<Texture> masks)
        {
            if (baseMat == null || clippedLevel == null || masks == null || masks.Count == 0)
                return baseMat;

            Texture composed = null;
            int count;
            if (masks.Count > MaxClipMasks)
            {
                composed = UnityData.IsInMainThread ? (Texture)GetOrComposeShared(masks) : null;
                count = composed != null ? 1 : MaxClipMasks;
            }
            else
            {
                count = masks.Count;
            }

            float borderUv = BorderUv(clippedLevel, baseMat);
            int borderKey = (int)Math.Round(borderUv * 100000f);
            return GetOrCreateMaskedMaterial(baseMat, masks, composed, count, borderUv, borderKey);
        }

        // 描边宽度换算成 UV：用被裁层贴图的宽度。
        private static float BorderUv(TextureLevels level, Material material)
        {
            float borderPx = Mathf.Max(0f, level.clipBorderWidth);
            float texWidth = 1f;
            if (material != null && material.mainTexture != null && material.mainTexture.width > 0)
                texWidth = material.mainTexture.width;
            return borderPx / texWidth;
        }

        // 把遮罩烘焙进材质（最多 4 张）。
        // DrawNow=false 走 Graphics.DrawMesh(...properties)（认属性块），
        // DrawNow=true 走 Material.SetPass + DrawMeshNow（只认材质），所以两条路都要有。
        public static Material GetMaskedMaterial(TextureLevelsToNode node, Material baseMat, PawnDrawParms parms)
        {
            if (node == null || baseMat == null)
                return baseMat;
            TextureLevels level = node.textureLevels;
            if (level == null || !level.usingClipShader)
                return baseMat;

            List<Texture> masks = GetMaskTextures(node, parms);
            if (masks.Count == 0)
                return baseMat;

            Texture composed = null;
            int count;
            if (masks.Count > MaxClipMasks)
            {
                composed = GetComposedMask(node, masks);
                count = composed != null ? 1 : MaxClipMasks;
            }
            else
            {
                count = masks.Count;
            }

            float borderUv = BorderUv(level, baseMat);
            int borderKey = (int)Math.Round(borderUv * 100000f);

            // 节点级缓存：命中时零分配。
            if (node.clipMaskedMaterialValid
                && ReferenceEquals(node.clipMaskedMaterialBase, baseMat)
                && node.clipMaskedMaterialBorder == borderKey
                && ReferenceEquals(node.clipMaskedMaterialTextures, masks)
                && ReferenceEquals(node.clipMaskedMaterialComposed, composed))
                return node.clipMaskedMaterial;

            Material result = GetOrCreateMaskedMaterial(baseMat, masks, composed, count, borderUv, borderKey);
            node.clipMaskedMaterial = result;
            node.clipMaskedMaterialBase = baseMat;
            node.clipMaskedMaterialTextures = masks;
            node.clipMaskedMaterialComposed = composed;
            node.clipMaskedMaterialBorder = borderKey;
            node.clipMaskedMaterialValid = true;
            return result;
        }

        private static Material GetOrCreateMaskedMaterial(Material baseMat, List<Texture> masks, Texture composed, int count, float borderUv, int borderKey)
        {
            StringBuilder kb = new StringBuilder();
            kb.Append(RuntimeHelpers.GetHashCode(baseMat)).Append('|').Append(borderKey).Append('|').Append(count);
            if (composed != null)
                kb.Append("c").Append(RuntimeHelpers.GetHashCode(composed));
            else
            {
                for (int i = 0; i < count; i++)
                    kb.Append('|').Append(RuntimeHelpers.GetHashCode(masks[i]));
            }
            string key = kb.ToString();

            lock (maskedMaterialLock)
            {
                Material cached;
                if (maskedMaterialCache.TryGetValue(key, out cached) && cached != null)
                    return cached;

                Material clone = new Material(baseMat);
                if (composed != null)
                    clone.SetTexture(ClipMaskTexNames[0], composed);
                else
                {
                    for (int i = 0; i < count; i++)
                        clone.SetTexture(ClipMaskTexNames[i], masks[i]);
                }
                clone.SetVector(ClipParamsName, new Vector4(borderUv, count, 0f, 0f));
                maskedMaterialCache[key] = clone;
                return clone;
            }
        }

        // ===================== 多遮罩合成 =====================

        // 取（或创建）这个遮罩集合的合成纹理。只能在主线程创建；worker 线程只用已有结果。
        private static Texture GetComposedMask(TextureLevelsToNode node, List<Texture> masks)
        {
            if (node != null && node.clipMaskComposedValid
                && node.clipMaskComposed != null
                && ReferenceEquals(node.clipMaskComposedSource, masks))
                return node.clipMaskComposed;

            if (!UnityData.IsInMainThread)
                return node != null && node.clipMaskComposedValid ? node.clipMaskComposed : null;

            Texture2D result = GetOrComposeShared(masks);
            if (result == null)
                return null;

            if (node != null)
            {
                node.clipMaskComposed = result;
                node.clipMaskComposedSource = masks;
                node.clipMaskComposedValid = true;
            }
            return result;
        }

        // 只走全局缓存（不挂节点）。展示架直接用它；节点路径也经由这里。
        private static Texture2D GetOrComposeShared(List<Texture> masks)
        {
            string key = BuildMaskSetKey(masks);
            Texture2D result = null;
            lock (composedLock)
            {
                ComposedEntry entry;
                if (composedCache.TryGetValue(key, out entry) && entry.Texture != null)
                {
                    entry.LastUse = ++composedUseCounter;
                    result = entry.Texture;
                }
            }

            if (result == null)
            {
                result = ComposeMasks(masks);
                if (result == null)
                    return null;
                lock (composedLock)
                {
                    composedCache[key] = new ComposedEntry { Texture = result, LastUse = ++composedUseCounter };
                    EvictComposedIfNeeded();
                }
            }
            return result;
        }

        private static string BuildMaskSetKey(List<Texture> masks)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < masks.Count; i++)
            {
                if (i > 0)
                    sb.Append('|');
                sb.Append(RuntimeHelpers.GetHashCode(masks[i]));
            }
            return sb.ToString();
        }

        // 调用方持有 composedLock。
        private static void EvictComposedIfNeeded()
        {
            while (composedCache.Count > MaxComposedTextures)
            {
                string oldestKey = null;
                int oldestUse = int.MaxValue;
                foreach (KeyValuePair<string, ComposedEntry> pair in composedCache)
                {
                    if (pair.Value.LastUse < oldestUse)
                    {
                        oldestUse = pair.Value.LastUse;
                        oldestKey = pair.Key;
                    }
                }
                if (oldestKey == null)
                    break;

                ComposedEntry evicted = composedCache[oldestKey];
                composedCache.Remove(oldestKey);
                if (evicted.Texture != null)
                    UnityEngine.Object.Destroy(evicted.Texture);
            }
        }

        // 把 N 张黑白遮罩压成一张：逐像素取最小（交集）。主线程执行，结果缓存。
        private static Texture2D ComposeMasks(List<Texture> masks)
        {
            int width = 0;
            int height = 0;
            for (int i = 0; i < masks.Count; i++)
            {
                Texture2D t = masks[i] as Texture2D;
                if (t == null)
                    continue;
                if (t.width > width)
                    width = t.width;
                if (t.height > height)
                    height = t.height;
            }
            if (width <= 0 || height <= 0)
                return null;
            width = Math.Min(width, 1024);
            height = Math.Min(height, 1024);

            Color32[] acc = null;
            for (int i = 0; i < masks.Count; i++)
            {
                Texture2D src = masks[i] as Texture2D;
                if (src == null)
                    continue;

                Texture2D readable = TextureAtlasHelper.MakeReadableTextureInstance(src);
                if (readable == null)
                    continue;

                Color32[] px = readable.GetPixels32();
                int sw = readable.width;
                int sh = readable.height;
                if (px != null && sw > 0 && sh > 0 && px.Length >= sw * sh)
                {
                    if (acc == null)
                    {
                        acc = new Color32[width * height];
                        Color32 white = new Color32(255, 255, 255, 255);
                        for (int k = 0; k < acc.Length; k++)
                            acc[k] = white;
                    }

                    for (int y = 0; y < height; y++)
                    {
                        int sy = y * sh / height;
                        if (sy >= sh)
                            sy = sh - 1;
                        int srcRow = sy * sw;
                        int dstRow = y * width;
                        for (int x = 0; x < width; x++)
                        {
                            int sx = x * sw / width;
                            if (sx >= sw)
                                sx = sw - 1;
                            byte r = px[srcRow + sx].r;
                            if (r < acc[dstRow + x].r)
                            {
                                Color32 c = acc[dstRow + x];
                                c.r = r;
                                acc[dstRow + x] = c;
                            }
                        }
                    }
                }

                if (!ReferenceEquals(readable, src))
                    UnityEngine.Object.Destroy(readable);
            }

            if (acc == null)
                return null;

            Texture2D result = new Texture2D(width, height, TextureFormat.RGBA32, false);
            result.SetPixels32(acc);
            result.Apply(false, true);
            return result;
        }

        // ===================== 选择 =====================

        // 同一节点、同一朝向、且渲染树没重建过时，缓存才有效。
        public static List<TextureLevelsToNode> GetMaskNodes(TextureLevelsToNode clippedNode, PawnDrawParms parms)
        {
            if (clippedNode.clipMaskResolved
                && clippedNode.clipMaskFacing == parms.facing
                && clippedNode.clipMaskVersion == treeVersion)
                return clippedNode.clipMaskNodes;

            List<TextureLevelsToNode> result = SelectMaskNodes(clippedNode, parms);
            clippedNode.clipMaskNodes = result;
            clippedNode.clipMaskFacing = parms.facing;
            clippedNode.clipMaskVersion = treeVersion;
            clippedNode.clipMaskResolved = true;
            return result;
        }

        private static List<TextureLevelsToNode> SelectMaskNodes(TextureLevelsToNode clippedNode, PawnDrawParms parms)
        {
            List<TextureLevelsToNode> result = new List<TextureLevelsToNode>();
            TextureLevels clipped = clippedNode.textureLevels;
            if (clipped == null || !clipped.canBeClipped || string.IsNullOrEmpty(clipped.clippingTag))
                return result;

            Pawn pawn = parms.pawn;
            if (pawn == null || pawn.Drawer == null || pawn.Drawer.renderer == null)
                return result;
            PawnRenderTree tree = pawn.Drawer.renderer.renderTree;
            if (tree == null || tree.rootNode == null)
                return result;

            List<TextureLevelsToNode> candidates = new List<TextureLevelsToNode>();
            CollectMaskNodes(tree.rootNode, clipped.clippingTag, candidates);
            if (candidates.Count == 0)
                return result;

            // 排序：priority 高的在前；并列时按被裁层的 useStaticYOffset 规则排序；再按遍历顺序稳定。
            for (int i = 1; i < candidates.Count; i++)
            {
                TextureLevelsToNode current = candidates[i];
                int j = i - 1;
                while (j >= 0 && ComesBefore(current, candidates[j], clipped, parms))
                {
                    candidates[j + 1] = candidates[j];
                    j--;
                }
                candidates[j + 1] = current;
            }

            int take = Math.Min(candidates.Count, MaxMaskCandidates);
            for (int i = 0; i < take; i++)
                result.Add(candidates[i]);

            DebugLogSelection(clipped, candidates, result, parms);
            return result;
        }

        private static bool ComesBefore(TextureLevelsToNode a, TextureLevelsToNode b, TextureLevels clipped, PawnDrawParms parms)
        {
            int pa = a.textureLevels != null ? a.textureLevels.priority : 0;
            int pb = b.textureLevels != null ? b.textureLevels.priority : 0;
            if (pa != pb)
                return pa > pb;

            if (clipped.useStaticYOffset)
            {
                float sa = OffsetScore(a.textureLevels, parms.facing);
                float sb = OffsetScore(b.textureLevels, parms.facing);
                if (!Mathf.Approximately(sa, sb))
                    return sa > sb;
            }
            else
            {
                float la = LayerOf(a, parms.facing);
                float lb = LayerOf(b, parms.facing);
                if (!Mathf.Approximately(la, lb))
                    return la > lb;
            }
            return false;
        }

        private static void CollectMaskNodes(PawnRenderNode node, string tag, List<TextureLevelsToNode> result)
        {
            if (node == null)
                return;
            TextureLevelsToNode tl = node as TextureLevelsToNode;
            if (tl != null && tl.textureLevels != null && tl.textureLevels.IsMaskProvider()
                && tl.textureLevels.toClippingTags.Contains(tag))
                result.Add(tl);

            if (node.children != null)
            {
                for (int i = 0; i < node.children.Length; i++)
                    CollectMaskNodes(node.children[i], tag, result);
            }
        }

        private static float OffsetScore(TextureLevels level, Rot4 facing)
        {
            if (level == null)
                return 0f;
            Vector3 offset = level.DrawOffsetForRot(facing);
            return offset.y;
        }

        private static float LayerOf(TextureLevelsToNode node, Rot4 facing)
        {
            TextureLevelsToNodeProperties props = node.CurProps;
            if (props == null)
                return 0f;
            float layer = props.baseLayer;
            if (props.drawData != null)
                layer = props.drawData.LayerForRot(facing, layer);
            return layer;
        }

        private static void DebugLogSelection(TextureLevels clipped, List<TextureLevelsToNode> candidates, List<TextureLevelsToNode> applied, PawnDrawParms parms)
        {
            if (NareisLibBase.Settings == null || !NareisLibBase.Settings.debugToggle)
                return;
            List<TextureLevels> candLevels = new List<TextureLevels>(candidates.Count);
            for (int i = 0; i < candidates.Count; i++)
                candLevels.Add(candidates[i].textureLevels);
            List<TextureLevels> appliedLevels = new List<TextureLevels>(applied.Count);
            for (int i = 0; i < applied.Count; i++)
                appliedLevels.Add(applied[i].textureLevels);
            LogSelection("", clipped, candLevels, appliedLevels, parms.facing);
        }

        // 通用选择日志（owner 用于区分 pawn 与展示架等来源）。
        public static void LogSelection(string owner, TextureLevels clipped, List<TextureLevels> candidates, List<TextureLevels> applied, Rot4 facing)
        {
            if (NareisLibBase.Settings == null || !NareisLibBase.Settings.debugToggle || clipped == null)
                return;
            owner = owner ?? "";

            string cand = "";
            for (int i = 0; i < candidates.Count; i++)
            {
                if (i > 0)
                    cand += ", ";
                cand += candidates[i].textureLevelsName + "(" + candidates[i].priority + ")";
            }
            if (cand == "")
                cand = "无";

            string used = "";
            for (int i = 0; i < applied.Count; i++)
            {
                if (i > 0)
                    used += ", ";
                used += applied[i].textureLevelsName;
            }
            if (used == "")
                used = "无";

            string key = owner + "|" + clipped.textureLevelsName + "|" + clipped.clippingTag + "|" + cand + "|" + used + "|" + facing.AsInt;
            bool firstTime;
            lock (maskTextureLock)
                firstTime = debugLoggedTags.Add(key);
            if (firstTime)
                Log.Message("[NareisLib] " + owner + "裁剪 " + clipped.textureLevelsName + " (tag=" + clipped.clippingTag + ") 候选=[" + cand + "] 应用=[" + used + "]");
        }

        private static void DebugLogNoMask(TextureLevels level, PawnDrawParms parms)
        {
            LogNoMask("", level, parms.facing);
        }

        public static void LogNoMask(string owner, TextureLevels level, Rot4 facing)
        {
            if (NareisLibBase.Settings == null || !NareisLibBase.Settings.debugToggle || level == null)
                return;
            owner = owner ?? "";
            string key = "nomask|" + owner + "|" + level.textureLevelsName + "|" + level.clippingTag + "|" + facing.AsInt;
            bool firstTime;
            lock (maskTextureLock)
                firstTime = debugLoggedTags.Add(key);
            if (firstTime)
                Log.Warning("[NareisLib] " + owner + "裁剪层 " + level.textureLevelsName + " 没拿到遮罩贴图（tag=" + level.clippingTag + "）");
        }

        // ===================== 贴图解析 =====================

        public static Texture ResolveMaskTexture(TextureLevelsToNode maskNode, PawnDrawParms parms)
        {
            if (maskNode == null)
                return null;
            Pawn pawn = parms.pawn;
            return ResolveMaskTexture(maskNode.textureLevels, parms.facing,
                GetPawnGender(pawn), GetPawnBodyType(pawn), GetPawnHeadType(pawn), GetPawnRotDrawMode(pawn));
        }

        // 不依赖 Pawn 的通用版本（展示架等非 pawn 树绘制用）。
        public static Texture ResolveMaskTexture(TextureLevels maskLevel, Rot4 facing, Gender gender, string bodyTypeName, string headTypeName, RotDrawMode rotMode)
        {
            bool pending;
            return ResolveMaskTexture(maskLevel, facing, gender, bodyTypeName, headTypeName, rotMode, out pending);
        }

        // pending = 在 worker 线程上未命中缓存、已把路径排队等主线程加载，本次返回 null 不代表真的没有遮罩。
        public static Texture ResolveMaskTexture(TextureLevels maskLevel, Rot4 facing, Gender gender, string bodyTypeName, string headTypeName, RotDrawMode rotMode, out bool pending)
        {
            pending = false;
            if (maskLevel == null || string.IsNullOrEmpty(maskLevel.clippingMaskPath))
                return null;

            string basePath = maskLevel.clippingMaskPath;
            string dir = DirectionSuffix(facing);
            List<string> suffixes = BuildVariantSuffixes(maskLevel, gender, bodyTypeName, headTypeName, rotMode);

            List<string> candidates = new List<string>();
            AddDirectionalCandidates(candidates, basePath, suffixes, dir);
            // 朝西且 west 图都不存在时，借用 east 的同一张图（同一套 UV，跟随网格一起镜像）。
            if (facing == Rot4.West)
                AddDirectionalCandidates(candidates, basePath, suffixes, "_east");

            bool onMainThread = UnityData.IsInMainThread;
            for (int i = 0; i < candidates.Count; i++)
            {
                string path = candidates[i];
                if (string.IsNullOrEmpty(path))
                    continue;

                Texture2D cached;
                if (TryGetCachedMaskTexture(path, out cached))
                {
                    if (cached != null)
                        return cached;
                    continue;
                }

                if (!onMainThread)
                {
                    for (int j = i; j < candidates.Count; j++)
                    {
                        if (!string.IsNullOrEmpty(candidates[j]))
                            QueueMaskTexture(candidates[j]);
                    }
                    pending = true;
                    return null;
                }

                Texture2D tex = LoadMaskTextureNow(path);
                if (tex != null)
                    return tex;
            }

            if (onMainThread)
            {
                Log.WarningOnce("[NareisLib] 找不到裁剪遮罩贴图：" + basePath + dir,
                    Gen.HashCombineInt(1850, basePath.GetHashCode()));
            }
            return null;
        }

        private static Gender GetPawnGender(Pawn pawn)
        {
            return pawn != null ? pawn.gender : Gender.None;
        }

        private static string GetPawnBodyType(Pawn pawn)
        {
            return pawn != null && pawn.story != null && pawn.story.bodyType != null ? pawn.story.bodyType.defName : null;
        }

        private static string GetPawnHeadType(Pawn pawn)
        {
            return pawn != null && pawn.story != null && pawn.story.headType != null ? pawn.story.headType.defName : null;
        }

        private static RotDrawMode GetPawnRotDrawMode(Pawn pawn)
        {
            return pawn != null && pawn.Drawer != null && pawn.Drawer.renderer != null
                ? pawn.Drawer.renderer.CurRotDrawMode
                : RotDrawMode.Fresh;
        }

        // 从最具体到最宽松：性别+体型/头型+状态 -> 性别+状态 -> 只有性别 -> 空。
        public static List<string> BuildVariantSuffixes(TextureLevels level, Pawn pawn)
        {
            return BuildVariantSuffixes(level, GetPawnGender(pawn), GetPawnBodyType(pawn), GetPawnHeadType(pawn), GetPawnRotDrawMode(pawn));
        }

        // 显式状态版：展示架等没有 Pawn 的地方直接填（gender / bodyType / headType / rotMode）。
        public static List<string> BuildVariantSuffixes(TextureLevels level, Gender gender, string bodyTypeName, string headTypeName, RotDrawMode rotMode)
        {
            List<string> list = new List<string>(4);

            string genderSuffix = "";
            if (level != null && level.hasGender && gender != Gender.None)
                genderSuffix = gender == Gender.Female ? "_Female" : "_Male";

            string type = "";
            if (level != null)
            {
                if (level.useBodyType)
                    type = string.IsNullOrEmpty(bodyTypeName) ? "" : "_" + bodyTypeName;
                else if (level.useHeadType)
                    type = string.IsNullOrEmpty(headTypeName) ? "" : "_" + headTypeName;
            }

            string cond = "";
            if (level != null)
            {
                if (level.hasRotting && rotMode == RotDrawMode.Rotting)
                    cond = "_Rotting";
                if (level.hasDessicated && rotMode == RotDrawMode.Dessicated)
                    cond = "_Dessicated";
            }

            AddVariantSuffix(list, genderSuffix + type + cond);
            AddVariantSuffix(list, genderSuffix + cond);
            AddVariantSuffix(list, genderSuffix);
            AddVariantSuffix(list, "");
            return list;
        }

        // 后缀列表允许空串（"无变体"也是有效的一档兜底）；普通去重方法会把空串丢掉。
        private static void AddVariantSuffix(List<string> list, string value)
        {
            if (!list.Contains(value))
                list.Add(value);
        }

        public static string BuildVariantSuffix(TextureLevels level, PawnDrawParms parms)
        {
            return BuildVariantSuffix(level, parms.pawn);
        }

        public static string BuildVariantSuffix(TextureLevels level, Pawn pawn)
        {
            List<string> list = BuildVariantSuffixes(level, pawn);
            return list.Count > 0 ? list[0] : "";
        }

        private static void AddDirectionalCandidates(List<string> list, string basePath, List<string> suffixes, string dir)
        {
            for (int i = 0; i < suffixes.Count; i++)
            {
                AddUniqueString(list, basePath + suffixes[i] + dir);
                AddUniqueString(list, basePath + suffixes[i]);
            }
        }

        private static void AddUniqueString(List<string> list, string value)
        {
            if (string.IsNullOrEmpty(value))
                return;
            if (!list.Contains(value))
                list.Add(value);
        }

        public static string DirectionSuffix(Rot4 facing)
        {
            if (facing == Rot4.South)
                return "_south";
            if (facing == Rot4.East)
                return "_east";
            if (facing == Rot4.North)
                return "_north";
            return "_west";
        }
    }

    // 只做一件事的子 worker：把裁剪遮罩写进材质属性块。
    public class ClipMaskSubWorker : PawnRenderSubWorker
    {
        public override void EditMaterialPropertyBlock(PawnRenderNode node, Material material, PawnDrawParms parms, ref MaterialPropertyBlock block)
        {
            base.EditMaterialPropertyBlock(node, material, parms, ref block);
            ClipMaskResolver.Apply(node as TextureLevelsToNode, material, parms, ref block);
        }
    }
}
