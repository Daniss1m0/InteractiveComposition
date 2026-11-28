using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

public class MonolithComposition : MonoBehaviour
{
    [Header("Rendering")]
    [Tooltip("Материал ProceduralMat со стандартным шейдером Sprites/Default")]
    public Material proceduralMaterial;

    [Header("Fracture Limits (Stop Only on Very Tiny Pieces)")]
    [Tooltip("Меньше этой площади кусочек уже нельзя делить")]
    public float minCuttableArea = 0.05f;
    [Tooltip("Меньше этой толщины (вписанный радиус) полоску уже нельзя делить")]
    public float minCuttableThickness = 0.050f;
    public int maxFragmentCount = 120;

    [Header("Mutual Gravity (LMB Hold)")]
    public float mutualGravityStrength = 2.7f;
    public float tensionLinkDistance = 3.2f;

    private class Shard
    {
        public List<Vector2> verts = new List<Vector2>();
        public Vector2 centroid;
        public float area;
        public float radius;
        public float inradius;
        public int generation;
        public int fusionCount;
        public float hueShift;
    }

    private Camera mainCam;
    private readonly List<Shard> shards = new List<Shard>();
    private float initialMonolithArea = 28f;

    // Input state (только ЛКМ + движение мыши)
    private Vector2 mouseWorld;
    private Vector2 lastMouseWorld;
    private float lmbDownTime;
    private Vector2 lmbDownPos;
    private bool lmbHolding;
    private float lastFusionTime = -10f;
    private bool hideCursorPreview = false;

    // Hover preview cache
    private int hoveredShardIndex = -1;
    private bool hasPreviewCut = false;
    private Vector2 previewCutA;
    private Vector2 previewCutB;

    // Layered procedural meshes (фон берётся напрямую из Main Camera)
    private Mesh shadowsMesh;
    private Mesh planesMesh;
    private Mesh linesMesh;
    private Mesh pointsMesh;

    private readonly List<Vector3> mVerts = new List<Vector3>();
    private readonly List<int> mTris = new List<int>();
    private readonly List<Color> mCols = new List<Color>();

    private void Awake()
    {
        mainCam = Camera.main;
        if (proceduralMaterial == null)
        {
            proceduralMaterial = new Material(Shader.Find("Sprites/Default"));
        }

        shadowsMesh = CreateLayer("Layer_Shadows", -2);
        planesMesh = CreateLayer("Layer_Planes", 0);
        linesMesh = CreateLayer("Layer_Lines", 1);
        pointsMesh = CreateLayer("Layer_Points", 2);
    }

    private void Start()
    {
        ResetToMonolith();
    }

    private Mesh CreateLayer(string layerName, int sortingOrder)
    {
        GameObject go = new GameObject(layerName);
        go.transform.SetParent(transform, false);

        MeshFilter mf = go.AddComponent<MeshFilter>();
        MeshRenderer mr = go.AddComponent<MeshRenderer>();
        mr.sharedMaterial = proceduralMaterial;
        mr.sortingOrder = sortingOrder;

        Mesh mesh = new Mesh { name = layerName };
        mesh.MarkDynamic();
        mf.sharedMesh = mesh;
        return mesh;
    }

    private void ResetToMonolith()
    {
        shards.Clear();
        hoveredShardIndex = -1;
        hasPreviewCut = false;

        List<Vector2> monolith = new List<Vector2>
        {
            new Vector2(-3.35f,  2.15f),
            new Vector2(-0.55f,  3.10f),
            new Vector2( 2.95f,  2.45f),
            new Vector2( 3.55f, -0.35f),
            new Vector2( 1.95f, -2.90f),
            new Vector2(-1.65f, -3.05f),
            new Vector2(-3.65f, -0.85f)
        };

        EnsureCCW(monolith);
        Shard root = CreateShard(monolith, 0, 0, 0f);
        initialMonolithArea = root.area;
        shards.Add(root);

        RebuildAllMeshes();
    }

    private void Update()
    {
        // Скрытые служебные клавиши для сдачи (PNG, сброс, выход)
        if (Input.GetKeyDown(KeyCode.Escape))
        {
            Application.Quit();
            return;
        }
        if (Input.GetKeyDown(KeyCode.R))
        {
            ResetToMonolith();
            return;
        }
        if (Input.GetKeyDown(KeyCode.P))
        {
            StartCoroutine(CaptureCleanScreenshot());
            return;
        }

        bool dirty = false;

        Vector3 mouseScreen = Input.mousePosition;
        mouseScreen.z = -mainCam.transform.position.z;
        mouseWorld = mainCam.ScreenToWorldPoint(mouseScreen);

        if ((mouseWorld - lastMouseWorld).sqrMagnitude > 0.000004f)
        {
            lastMouseWorld = mouseWorld;
            dirty = true;
        }

        // ТОЛЬКО ЛЕВАЯ КНОПКА МЫШИ:
        // короткий клик — раскол (пока кусочек не стал совсем крошечным)
        // удержание — взаимное притяжение и слияние в новые цельные формы
        if (Input.GetMouseButtonDown(0))
        {
            lmbDownTime = Time.time;
            lmbDownPos = mouseWorld;
            lmbHolding = false;
            dirty = true;
        }

        if (Input.GetMouseButton(0))
        {
            if (Time.time - lmbDownTime > 0.17f || Vector2.Distance(mouseWorld, lmbDownPos) > 0.14f)
            {
                lmbHolding = true;
                ApplyMutualGravityAndSynthesize();
                dirty = true;
            }
        }

        if (Input.GetMouseButtonUp(0))
        {
            if (!lmbHolding)
            {
                ExecuteLeftClick(mouseWorld);
            }
            lmbHolding = false;
            dirty = true;
        }

        if (dirty)
        {
            UpdateHoverPreview();
            RebuildAllMeshes();
        }
    }

    private void UpdateHoverPreview()
    {
        hoveredShardIndex = -1;
        hasPreviewCut = false;

        if (lmbHolding || hideCursorPreview) return;

        for (int i = shards.Count - 1; i >= 0; i--)
        {
            if (PointInConvexPolygon(mouseWorld, shards[i].verts))
            {
                if (TryComputeValidSplit(shards[i], mouseWorld, out _, out _, out _, out previewCutA, out previewCutB))
                {
                    hoveredShardIndex = i;
                    hasPreviewCut = true;
                }
                break;
            }
        }
    }

    private bool CanSplitShard(Shard s)
    {
        return s.area >= minCuttableArea
            && s.inradius >= minCuttableThickness
            && shards.Count < maxFragmentCount;
    }

    private bool TryComputeValidSplit(
        Shard s,
        Vector2 cursorPos,
        out List<Vector2> posPoly,
        out List<Vector2> negPoly,
        out Vector2 normal,
        out Vector2 cutA,
        out Vector2 cutB)
    {
        posPoly = null;
        negPoly = null;
        normal = Vector2.zero;
        cutA = Vector2.zero;
        cutB = Vector2.zero;

        if (!CanSplitShard(s)) return false;

        Vector2 origin = ComputeSafeCutOrigin(s, cursorPos);
        normal = ComputeCutNormal(s, origin);

        // Сначала пробуем разрез через позицию курсора
        if (TryBuildSplit(s.verts, origin, normal, out posPoly, out negPoly, out cutA, out cutB))
            return true;

        // Если курсор слишком близко к углу (получилась бы микро-щепка), мягко переносим разрез через центр куска
        return TryBuildSplit(s.verts, s.centroid, normal, out posPoly, out negPoly, out cutA, out cutB);
    }

    private bool TryBuildSplit(
        List<Vector2> poly,
        Vector2 origin,
        Vector2 normal,
        out List<Vector2> posPoly,
        out List<Vector2> negPoly,
        out Vector2 cutA,
        out Vector2 cutB)
    {
        posPoly = null;
        negPoly = null;
        cutA = Vector2.zero;
        cutB = Vector2.zero;

        if (!FindCutSegment(poly, origin, normal, out cutA, out cutB))
            return false;

        ClipConvexPolygon(poly, origin, normal, out posPoly, out negPoly);
        if (posPoly.Count < 3 || negPoly.Count < 3)
            return false;

        // Минимальный защитный порог, чтобы не возникали вырожденные нулевые щепки
        float areaA = Mathf.Abs(SignedArea(posPoly));
        float areaB = Mathf.Abs(SignedArea(negPoly));
        if (areaA < 0.05f || areaB < 0.05f)
            return false;

        float thickA = ComputeInradius(posPoly, ComputePolygonCentroid(posPoly));
        float thickB = ComputeInradius(negPoly, ComputePolygonCentroid(negPoly));
        if (thickA < 0.04f || thickB < 0.04f)
            return false;

        return true;
    }

    private void ExecuteLeftClick(Vector2 clickPos)
    {
        int hitIndex = -1;
        for (int i = shards.Count - 1; i >= 0; i--)
        {
            if (PointInConvexPolygon(clickPos, shards[i].verts))
            {
                hitIndex = i;
                break;
            }
        }

        if (hitIndex < 0) return;

        TrySplitShard(hitIndex, clickPos);
    }

    private bool TrySplitShard(int index, Vector2 clickPos)
    {
        Shard s = shards[index];

        if (!TryComputeValidSplit(s, clickPos, out List<Vector2> posPoly, out List<Vector2> negPoly, out Vector2 normal, out _, out _))
            return false;

        float gap = Mathf.Lerp(0.03f, 0.12f, Mathf.Clamp01(s.area / 12f));
        TranslatePolygon(posPoly, normal * gap);
        TranslatePolygon(negPoly, -normal * gap);

        Shard shardA = CreateShard(posPoly, s.generation + 1, s.fusionCount, s.hueShift);
        Shard shardB = CreateShard(negPoly, s.generation + 1, s.fusionCount, s.hueShift);
        ClampShardInsideViewport(shardA);
        ClampShardInsideViewport(shardB);

        shards.RemoveAt(index);
        shards.Add(shardA);
        shards.Add(shardB);

        return true;
    }

    // =========================================================================
    // ВЗАИМНОЕ ПРИТЯЖЕНИЕ ДРУГ К ДРУГУ И БЕСКОНЕЧНОЕ СЛИЯНИЕ С СОХРАНЕНИЕМ ПЛОЩАДИ
    // =========================================================================

    private void ApplyMutualGravityAndSynthesize()
    {
        float dt = Time.deltaTime;
        Vector2 globalCenter = ComputeGlobalCenterOfMass();

        if (shards.Count >= 2)
        {
            Vector2[] deltas = new Vector2[shards.Count];

            for (int i = 0; i < shards.Count; i++)
            {
                Vector2 pull = Vector2.zero;
                for (int j = 0; j < shards.Count; j++)
                {
                    if (i == j) continue;
                    Vector2 diff = shards[j].centroid - shards[i].centroid;
                    float dist = diff.magnitude;
                    if (dist > 0.01f)
                    {
                        float weight = Mathf.Sqrt(Mathf.Max(shards[j].area, 0.2f)) / (dist + 1.15f);
                        pull += (diff / dist) * weight;
                    }
                }

                Vector2 toGlobal = globalCenter - shards[i].centroid;
                if (toGlobal.magnitude > 0.05f)
                {
                    Vector2 dir = toGlobal.normalized;
                    Vector2 swirl = new Vector2(-dir.y, dir.x) * 0.14f;
                    pull += (dir + swirl) * 0.90f;
                }

                if (pull.sqrMagnitude > 0.0001f)
                {
                    float speed = mutualGravityStrength * Mathf.Clamp(2.1f / Mathf.Sqrt(Mathf.Max(shards[i].area, 0.35f)), 0.55f, 1.55f);
                    deltas[i] = pull.normalized * (speed * dt);
                }
            }

            for (int i = 0; i < shards.Count; i++)
            {
                TranslatePolygon(shards[i].verts, deltas[i]);
                UpdateShardMetrics(shards[i]);
                ClampShardInsideViewport(shards[i]);
            }
        }
        else if (shards.Count == 1)
        {
            Shard only = shards[0];
            Vector2 toOrigin = -only.centroid;
            if (toOrigin.magnitude > 0.04f)
            {
                TranslatePolygon(only.verts, toOrigin.normalized * Mathf.Min(toOrigin.magnitude, 2.0f * dt));
            }
            for (int i = 0; i < only.verts.Count; i++)
            {
                only.verts[i] = RotateAround(only.verts[i], only.centroid, 0.35f * dt);
            }
            UpdateShardMetrics(only);
            ClampShardInsideViewport(only);
            return;
        }

        if (Time.time - lastFusionTime < 0.18f) return;

        if (TryFuseTouchingShards())
        {
            lastFusionTime = Time.time;
        }
    }

    private bool TryFuseTouchingShards()
    {
        if (shards.Count < 2) return false;

        int bestA = -1, bestB = -1;
        float bestRatio = float.MaxValue;

        for (int i = 0; i < shards.Count; i++)
        {
            for (int j = i + 1; j < shards.Count; j++)
            {
                float dist = Vector2.Distance(shards[i].centroid, shards[j].centroid);
                float touchDist = (shards[i].radius + shards[j].radius) * 0.92f + 0.14f;
                if (dist <= touchDist)
                {
                    float ratio = dist / Mathf.Max(touchDist, 0.01f);
                    if (ratio < bestRatio)
                    {
                        bestRatio = ratio;
                        bestA = i;
                        bestB = j;
                    }
                }
            }
        }

        if (bestA < 0 || bestB < 0) return false;

        Shard sA = shards[bestA];
        Shard sB = shards[bestB];

        float preservedArea = Mathf.Clamp(sA.area + sB.area, 0.4f, initialMonolithArea * 1.04f);

        List<Vector2> combined = new List<Vector2>(sA.verts.Count + sB.verts.Count);
        Vector2 fuseCenter = (sA.centroid * sA.area + sB.centroid * sB.area) / Mathf.Max(sA.area + sB.area, 0.01f);

        float rot = ((sA.fusionCount + sB.fusionCount) % 2 == 0 ? 1f : -1f) * 0.14f;
        for (int i = 0; i < sA.verts.Count; i++)
            combined.Add(RotateAround(sA.verts[i], fuseCenter, rot));
        for (int i = 0; i < sB.verts.Count; i++)
            combined.Add(RotateAround(sB.verts[i], fuseCenter, -rot));

        List<Vector2> hull = ComputeConvexHull(combined);
        int targetVerts = 5 + ((sA.fusionCount + sB.fusionCount + 1) % 3);
        SimplifyConvexPolygon(hull, targetVerts);
        EnsureCCW(hull);
        ScalePolygonToExactArea(hull, preservedArea);

        int newGen = Mathf.Max(1, Mathf.Min(sA.generation, sB.generation));
        int newFusion = Mathf.Max(sA.fusionCount, sB.fusionCount) + 1;
        float newHue = (newFusion * 0.23f) % 1f;

        shards.RemoveAt(bestB);
        shards.RemoveAt(bestA);

        Shard fused = CreateShard(hull, newGen, newFusion, newHue);
        ClampShardInsideViewport(fused);
        shards.Add(fused);

        return true;
    }

    private Vector2 ComputeGlobalCenterOfMass()
    {
        Vector2 sum = Vector2.zero;
        float totalWeight = 0f;

        for (int i = 0; i < shards.Count; i++)
        {
            float w = Mathf.Max(shards[i].area, 0.2f);
            sum += shards[i].centroid * w;
            totalWeight += w;
        }
        return totalWeight > 0.001f ? sum / totalWeight : Vector2.zero;
    }

    // =========================================================================
    // RENDERING
    // =========================================================================

    private void RebuildAllMeshes()
    {
        BuildShadowsMesh();
        BuildPlanesMesh();
        BuildLinesMesh();
        BuildPointsMesh();
    }

    private void BuildShadowsMesh()
    {
        mVerts.Clear(); mTris.Clear(); mCols.Clear();

        Vector2 shadowOffset = new Vector2(0.09f, -0.13f);
        Color shadowCore = Srgb(0.008f, 0.012f, 0.018f, 0.45f);
        Color shadowEdge = Srgb(0.008f, 0.012f, 0.018f, 0.00f);

        for (int i = 0; i < shards.Count; i++)
        {
            Shard s = shards[i];
            int n = s.verts.Count;
            Vector2 c = s.centroid + shadowOffset;

            int centerIdx = mVerts.Count;
            mVerts.Add(c);
            mCols.Add(shadowCore);

            for (int v = 0; v < n; v++)
            {
                Vector2 p = s.verts[v] + shadowOffset;
                Vector2 outDir = (p - c).sqrMagnitude > 0.0001f ? (p - c).normalized : Vector2.up;

                mVerts.Add(p);
                mCols.Add(shadowCore);

                mVerts.Add(p + outDir * 0.20f);
                mCols.Add(shadowEdge);
            }

            for (int v = 0; v < n; v++)
            {
                int next = (v + 1) % n;
                int currIn = centerIdx + 1 + v * 2;
                int currOut = currIn + 1;
                int nextIn = centerIdx + 1 + next * 2;
                int nextOut = nextIn + 1;

                mTris.Add(centerIdx); mTris.Add(currIn); mTris.Add(nextIn);
                mTris.Add(currIn); mTris.Add(currOut); mTris.Add(nextOut);
                mTris.Add(currIn); mTris.Add(nextOut); mTris.Add(nextIn);
            }
        }

        CommitMesh(shadowsMesh);
    }

    private void BuildPlanesMesh()
    {
        mVerts.Clear(); mTris.Clear(); mCols.Clear();

        for (int i = 0; i < shards.Count; i++)
        {
            Shard s = shards[i];
            bool hovered = (i == hoveredShardIndex && !lmbHolding && !hideCursorPreview);
            float areaFactor = Mathf.Clamp01((s.area - 0.3f) / 26f);

            GetShardPalette(s, areaFactor, hovered, out Color baseDark, out Color baseLight, out Color rimColor);

            float minDiag = float.MaxValue, maxDiag = float.MinValue;
            for (int v = 0; v < s.verts.Count; v++)
            {
                float d = s.verts[v].y - s.verts[v].x * 0.52f;
                if (d < minDiag) minDiag = d;
                if (d > maxDiag) maxDiag = d;
            }
            float span = Mathf.Max(maxDiag - minDiag, 0.001f);

            int centerIdx = mVerts.Count;
            float cDiag = s.centroid.y - s.centroid.x * 0.52f;
            float cT = Mathf.Clamp01((cDiag - minDiag) / span);
            mVerts.Add(s.centroid);
            mCols.Add(Color.Lerp(baseDark, baseLight, cT));

            int n = s.verts.Count;
            for (int v = 0; v < n; v++)
            {
                Vector2 p = s.verts[v];
                float t = Mathf.Clamp01(((p.y - p.x * 0.52f) - minDiag) / span);
                mVerts.Add(p);
                mCols.Add(Color.Lerp(baseDark, baseLight, t));
            }

            for (int v = 0; v < n; v++)
            {
                mTris.Add(centerIdx);
                mTris.Add(centerIdx + 1 + v);
                mTris.Add(centerIdx + 1 + ((v + 1) % n));
            }

            float rimWidth = hovered ? 0.034f : 0.022f;
            for (int v = 0; v < n; v++)
            {
                AddSoftLine(s.verts[v], s.verts[(v + 1) % n], rimWidth, rimColor, 0.55f);
            }
        }

        CommitMesh(planesMesh);
    }

    private void BuildLinesMesh()
    {
        mVerts.Clear(); mTris.Clear(); mCols.Clear();

        // 1. Деликатная линия-прицел будущего разлома (появляется, пока кусочек не слишком крошечный)
        if (hasPreviewCut && !lmbHolding && !hideCursorPreview)
        {
            AddSoftLine(previewCutA, previewCutB, 0.060f, Srgb(0.75f, 0.98f, 1.00f, 0.18f), 1.0f);
            AddSoftLine(previewCutA, previewCutB, 0.015f, Srgb(0.95f, 1.00f, 1.00f, 0.78f), 0.4f);
        }

        // 2. При удержании ЛКМ: линии взаимного притяжения между ближайшими вершинами плоскостей
        if (lmbHolding && !hideCursorPreview)
        {
            for (int i = 0; i < shards.Count; i++)
            {
                for (int j = i + 1; j < shards.Count; j++)
                {
                    FindClosestVertexPair(shards[i].verts, shards[j].verts, out Vector2 vA, out Vector2 vB, out float dist);
                    if (dist < tensionLinkDistance && dist > 0.08f)
                    {
                        float alpha = (1f - dist / tensionLinkDistance) * 0.62f;
                        AddSoftLine(vA, vB, 0.055f, Srgb(0.45f, 0.95f, 0.95f, alpha * 0.25f), 1.0f);
                        AddSoftLine(vA, vB, 0.018f, Srgb(0.78f, 0.99f, 1.00f, alpha), 0.55f);
                    }
                }
            }
        }

        CommitMesh(linesMesh);
    }

    private void BuildPointsMesh()
    {
        mVerts.Clear(); mTris.Clear(); mCols.Clear();

        // 1. Светящиеся узлы строго на углах (вершинах) всех плоскостей
        for (int i = 0; i < shards.Count; i++)
        {
            Shard s = shards[i];
            bool hovered = (i == hoveredShardIndex && !lmbHolding && !hideCursorPreview);

            Color glowCol = Srgb(0.45f, 0.96f, 0.96f, hovered ? 0.38f : 0.24f);
            Color coreCol = Srgb(0.92f, 1.00f, 1.00f, hovered ? 0.98f : 0.88f);

            // На крошечных осколках делаем точки чуть миниатюрнее, чтобы они не сливались
            float sizeScale = Mathf.Lerp(0.68f, 1.0f, Mathf.Clamp01(s.inradius / 0.32f));
            float dotSize = (hovered ? 0.042f : 0.033f) * sizeScale;

            for (int v = 0; v < s.verts.Count; v++)
            {
                AddGlowCircle(s.verts[v], dotSize * 2.8f, glowCol, 18);
                AddCrispCircle(s.verts[v], dotSize, coreCol, 18);
            }
        }

        // 2. Точки на кромках плоскости в местах входа/выхода линии-прицела
        if (!lmbHolding && !hideCursorPreview && hasPreviewCut)
        {
            AddGlowCircle(previewCutA, 0.095f, Srgb(0.65f, 1.0f, 1.0f, 0.36f), 16);
            AddCrispCircle(previewCutA, 0.036f, Srgb(1.0f, 1.0f, 1.0f, 0.98f), 16);

            AddGlowCircle(previewCutB, 0.095f, Srgb(0.65f, 1.0f, 1.0f, 0.36f), 16);
            AddCrispCircle(previewCutB, 0.036f, Srgb(1.0f, 1.0f, 1.0f, 0.98f), 16);
        }

        CommitMesh(pointsMesh);
    }

    private void GetShardPalette(Shard s, float areaFactor, bool hovered, out Color darkCol, out Color lightCol, out Color rimCol)
    {
        float shift = Mathf.Sin(s.hueShift * Mathf.PI * 2f) * 0.5f + 0.5f;

        Color largeDark  = Color.Lerp(Srgb(0.06f, 0.26f, 0.35f, 0.96f), Srgb(0.09f, 0.21f, 0.42f, 0.96f), shift);
        Color largeLight = Color.Lerp(Srgb(0.14f, 0.54f, 0.60f, 0.97f), Srgb(0.18f, 0.50f, 0.72f, 0.97f), shift);

        Color smallDark  = Color.Lerp(Srgb(0.09f, 0.44f, 0.52f, 0.95f), Srgb(0.12f, 0.36f, 0.60f, 0.95f), shift);
        Color smallLight = Color.Lerp(Srgb(0.24f, 0.78f, 0.78f, 0.97f), Srgb(0.30f, 0.72f, 0.88f, 0.97f), shift);

        darkCol  = Color.Lerp(smallDark, largeDark, areaFactor);
        lightCol = Color.Lerp(smallLight, largeLight, areaFactor);
        rimCol   = hovered
            ? Srgb(0.80f, 0.99f, 1.00f, 0.90f)
            : Srgb(0.56f, 0.92f, 0.94f, 0.62f);

        if (hovered)
        {
            darkCol  = Color.Lerp(darkCol, Color.white, 0.06f);
            lightCol = Color.Lerp(lightCol, Color.white, 0.12f);
        }
    }

    private static Color Srgb(float r, float g, float b, float a = 1f)
    {
        Color c = new Color(r, g, b, a);
        return QualitySettings.activeColorSpace == ColorSpace.Linear ? c.linear : c;
    }

    private void AddSoftLine(Vector2 a, Vector2 b, float width, Color color, float featherRatio)
    {
        Vector2 diff = b - a;
        float len = diff.magnitude;
        if (len < 0.0001f) return;

        Vector2 dir = diff / len;
        Vector2 perp = new Vector2(-dir.y, dir.x);
        float halfW = width * 0.5f;
        float feather = Mathf.Clamp01(featherRatio);

        Color transparent = new Color(color.r, color.g, color.b, 0f);

        if (feather >= 0.95f)
        {
            Vector2 pOuter = perp * halfW;
            int v = mVerts.Count;
            mVerts.Add(a - pOuter); mCols.Add(transparent);
            mVerts.Add(a);          mCols.Add(color);
            mVerts.Add(a + pOuter); mCols.Add(transparent);
            mVerts.Add(b - pOuter); mCols.Add(transparent);
            mVerts.Add(b);          mCols.Add(color);
            mVerts.Add(b + pOuter); mCols.Add(transparent);

            mTris.Add(v + 0); mTris.Add(v + 1); mTris.Add(v + 4);
            mTris.Add(v + 0); mTris.Add(v + 4); mTris.Add(v + 3);
            mTris.Add(v + 1); mTris.Add(v + 2); mTris.Add(v + 5);
            mTris.Add(v + 1); mTris.Add(v + 5); mTris.Add(v + 4);
        }
        else
        {
            float coreHalfW = halfW * (1f - feather);
            Vector2 pOuter = perp * halfW;
            Vector2 pInner = perp * coreHalfW;

            int v = mVerts.Count;
            mVerts.Add(a - pOuter); mCols.Add(transparent);
            mVerts.Add(a - pInner); mCols.Add(color);
            mVerts.Add(a + pInner); mCols.Add(color);
            mVerts.Add(a + pOuter); mCols.Add(transparent);

            mVerts.Add(b - pOuter); mCols.Add(transparent);
            mVerts.Add(b - pInner); mCols.Add(color);
            mVerts.Add(b + pInner); mCols.Add(color);
            mVerts.Add(b + pOuter); mCols.Add(transparent);

            mTris.Add(v + 0); mTris.Add(v + 1); mTris.Add(v + 5);
            mTris.Add(v + 0); mTris.Add(v + 5); mTris.Add(v + 4);
            mTris.Add(v + 1); mTris.Add(v + 2); mTris.Add(v + 6);
            mTris.Add(v + 1); mTris.Add(v + 6); mTris.Add(v + 5);
            mTris.Add(v + 2); mTris.Add(v + 3); mTris.Add(v + 7);
            mTris.Add(v + 2); mTris.Add(v + 7); mTris.Add(v + 6);
        }
    }

    private void AddCrispCircle(Vector2 center, float radius, Color color, int segments)
    {
        float innerR = radius * 0.80f;
        float outerR = radius * 1.12f;
        Color transparent = new Color(color.r, color.g, color.b, 0f);

        int centerIdx = mVerts.Count;
        mVerts.Add(center);
        mCols.Add(color);

        float step = Mathf.PI * 2f / segments;
        for (int i = 0; i <= segments; i++)
        {
            float a = i * step;
            Vector2 dir = new Vector2(Mathf.Cos(a), Mathf.Sin(a));

            mVerts.Add(center + dir * innerR);
            mCols.Add(color);

            mVerts.Add(center + dir * outerR);
            mCols.Add(transparent);

            if (i > 0)
            {
                int prevIn = centerIdx + 1 + (i - 1) * 2;
                int prevOut = prevIn + 1;
                int currIn = centerIdx + 1 + i * 2;
                int currOut = currIn + 1;

                mTris.Add(centerIdx); mTris.Add(prevIn); mTris.Add(currIn);
                mTris.Add(prevIn); mTris.Add(prevOut); mTris.Add(currOut);
                mTris.Add(prevIn); mTris.Add(currOut); mTris.Add(currIn);
            }
        }
    }

    private void AddGlowCircle(Vector2 center, float radius, Color color, int segments)
    {
        Color transparent = new Color(color.r, color.g, color.b, 0f);

        int centerIdx = mVerts.Count;
        mVerts.Add(center);
        mCols.Add(color);

        float step = Mathf.PI * 2f / segments;
        for (int i = 0; i <= segments; i++)
        {
            float a = i * step;
            mVerts.Add(center + new Vector2(Mathf.Cos(a) * radius, Mathf.Sin(a) * radius));
            mCols.Add(transparent);

            if (i > 0)
            {
                mTris.Add(centerIdx);
                mTris.Add(centerIdx + i);
                mTris.Add(centerIdx + i + 1);
            }
        }
    }

    private void CommitMesh(Mesh mesh)
    {
        mesh.Clear();
        mesh.SetVertices(mVerts);
        mesh.SetColors(mCols);
        mesh.SetTriangles(mTris, 0);
        mesh.RecalculateBounds();
    }

    // =========================================================================
    // GEOMETRY ENGINE
    // =========================================================================

    private void FindClosestVertexPair(List<Vector2> polyA, List<Vector2> polyB, out Vector2 bestA, out Vector2 bestB, out float bestDist)
    {
        bestA = Vector2.zero;
        bestB = Vector2.zero;
        float bestSq = float.MaxValue;

        for (int i = 0; i < polyA.Count; i++)
        {
            for (int j = 0; j < polyB.Count; j++)
            {
                float dSq = (polyA[i] - polyB[j]).sqrMagnitude;
                if (dSq < bestSq)
                {
                    bestSq = dSq;
                    bestA = polyA[i];
                    bestB = polyB[j];
                }
            }
        }
        bestDist = Mathf.Sqrt(bestSq);
    }

    private static float ComputeInradius(List<Vector2> poly, Vector2 centroid)
    {
        float minDist = float.MaxValue;
        int n = poly.Count;
        if (n < 3) return 0f;

        for (int i = 0; i < n; i++)
        {
            Vector2 a = poly[i];
            Vector2 b = poly[(i + 1) % n];
            float edgeLen = Vector2.Distance(a, b);
            if (edgeLen < 0.0001f) continue;

            float dist = Cross(a, b, centroid) / edgeLen;
            if (dist < minDist) minDist = dist;
        }
        return minDist == float.MaxValue ? 0f : Mathf.Max(0f, minDist);
    }

    private static void ScalePolygonToExactArea(List<Vector2> poly, float targetArea)
    {
        float currentArea = Mathf.Abs(SignedArea(poly));
        if (currentArea < 0.001f) return;

        Vector2 center = ComputePolygonCentroid(poly);
        float scale = Mathf.Sqrt(targetArea / currentArea);

        for (int i = 0; i < poly.Count; i++)
        {
            poly[i] = center + (poly[i] - center) * scale;
        }
    }

    private static Vector2 ComputePolygonCentroid(List<Vector2> poly)
    {
        float area2 = 0f;
        Vector2 c = Vector2.zero;
        int n = poly.Count;
        for (int i = 0; i < n; i++)
        {
            Vector2 p0 = poly[i];
            Vector2 p1 = poly[(i + 1) % n];
            float cross = p0.x * p1.y - p1.x * p0.y;
            area2 += cross;
            c += (p0 + p1) * cross;
        }
        if (Mathf.Abs(area2) > 0.0001f) return c / (3f * area2);
        return n > 0 ? poly[0] : Vector2.zero;
    }

    private static Vector2 RotateAround(Vector2 point, Vector2 pivot, float radians)
    {
        float cos = Mathf.Cos(radians);
        float sin = Mathf.Sin(radians);
        Vector2 d = point - pivot;
        return pivot + new Vector2(d.x * cos - d.y * sin, d.x * sin + d.y * cos);
    }

    private Vector2 ComputeSafeCutOrigin(Shard s, Vector2 desired)
    {
        return Vector2.Lerp(desired, s.centroid, 0.18f);
    }

    private Vector2 ComputeCutNormal(Shard s, Vector2 origin)
    {
        Vector2 offset = origin - s.centroid;
        if (offset.sqrMagnitude > 0.01f)
        {
            return offset.normalized;
        }
        float angle = s.generation * 1.18f + 0.4f;
        return new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
    }

    private bool FindCutSegment(List<Vector2> poly, Vector2 origin, Vector2 normal, out Vector2 cutA, out Vector2 cutB)
    {
        cutA = Vector2.zero;
        cutB = Vector2.zero;
        int found = 0;

        int n = poly.Count;
        for (int i = 0; i < n; i++)
        {
            Vector2 a = poly[i];
            Vector2 b = poly[(i + 1) % n];
            float da = Vector2.Dot(a - origin, normal);
            float db = Vector2.Dot(b - origin, normal);

            if ((da >= 0f && db < 0f) || (da < 0f && db >= 0f))
            {
                float t = da / (da - db);
                Vector2 hit = a + (b - a) * t;
                if (found == 0) { cutA = hit; found = 1; }
                else { cutB = hit; found = 2; break; }
            }
        }
        return found == 2 && (cutB - cutA).sqrMagnitude > 0.001f;
    }

    private void ClipConvexPolygon(List<Vector2> poly, Vector2 origin, Vector2 normal,
        out List<Vector2> posPoly, out List<Vector2> negPoly)
    {
        posPoly = new List<Vector2>();
        negPoly = new List<Vector2>();

        int n = poly.Count;
        for (int i = 0; i < n; i++)
        {
            Vector2 a = poly[i];
            Vector2 b = poly[(i + 1) % n];
            float da = Vector2.Dot(a - origin, normal);
            float db = Vector2.Dot(b - origin, normal);

            if (da >= 0f) AddUniqueVertex(posPoly, a);
            if (da <= 0f) AddUniqueVertex(negPoly, a);

            if ((da > 0f && db < 0f) || (da < 0f && db > 0f))
            {
                float t = da / (da - db);
                Vector2 inter = a + (b - a) * t;
                AddUniqueVertex(posPoly, inter);
                AddUniqueVertex(negPoly, inter);
            }
        }

        EnsureCCW(posPoly);
        EnsureCCW(negPoly);
    }

    private static List<Vector2> ComputeConvexHull(List<Vector2> pts)
    {
        if (pts.Count <= 3) return new List<Vector2>(pts);

        List<Vector2> sorted = new List<Vector2>(pts);
        sorted.Sort((a, b) => a.x != b.x ? a.x.CompareTo(b.x) : a.y.CompareTo(b.y));

        List<Vector2> lower = new List<Vector2>();
        for (int i = 0; i < sorted.Count; i++)
        {
            while (lower.Count >= 2 && Cross(lower[lower.Count - 2], lower[lower.Count - 1], sorted[i]) <= 0f)
                lower.RemoveAt(lower.Count - 1);
            lower.Add(sorted[i]);
        }

        List<Vector2> upper = new List<Vector2>();
        for (int i = sorted.Count - 1; i >= 0; i--)
        {
            while (upper.Count >= 2 && Cross(upper[upper.Count - 2], upper[upper.Count - 1], sorted[i]) <= 0f)
                upper.RemoveAt(upper.Count - 1);
            upper.Add(sorted[i]);
        }

        lower.RemoveAt(lower.Count - 1);
        upper.RemoveAt(upper.Count - 1);
        lower.AddRange(upper);
        return lower;
    }

    private static void SimplifyConvexPolygon(List<Vector2> poly, int maxVerts)
    {
        while (poly.Count > maxVerts && poly.Count > 3)
        {
            int removeIdx = 0;
            float minTriArea = float.MaxValue;
            int n = poly.Count;
            for (int i = 0; i < n; i++)
            {
                Vector2 prev = poly[(i - 1 + n) % n];
                Vector2 curr = poly[i];
                Vector2 next = poly[(i + 1) % n];
                float triArea = Mathf.Abs(Cross(prev, curr, next)) * 0.5f;
                if (triArea < minTriArea)
                {
                    minTriArea = triArea;
                    removeIdx = i;
                }
            }
            poly.RemoveAt(removeIdx);
        }
    }

    private Shard CreateShard(List<Vector2> verts, int generation, int fusionCount, float hueShift)
    {
        Shard s = new Shard
        {
            verts = verts,
            generation = generation,
            fusionCount = fusionCount,
            hueShift = hueShift
        };
        UpdateShardMetrics(s);
        return s;
    }

    private void UpdateShardMetrics(Shard s)
    {
        s.area = Mathf.Abs(SignedArea(s.verts));
        s.centroid = ComputePolygonCentroid(s.verts);
        s.radius = Mathf.Sqrt(Mathf.Max(s.area, 0.1f) / Mathf.PI);
        s.inradius = ComputeInradius(s.verts, s.centroid);
    }

    private void ClampShardInsideViewport(Shard s)
    {
        float margin = 0.45f;
        Vector3 min = mainCam.ViewportToWorldPoint(new Vector3(0f, 0f, -mainCam.transform.position.z));
        Vector3 max = mainCam.ViewportToWorldPoint(new Vector3(1f, 1f, -mainCam.transform.position.z));

        float minX = float.MaxValue, maxX = float.MinValue;
        float minY = float.MaxValue, maxY = float.MinValue;
        for (int i = 0; i < s.verts.Count; i++)
        {
            Vector2 v = s.verts[i];
            if (v.x < minX) minX = v.x;
            if (v.x > maxX) maxX = v.x;
            if (v.y < minY) minY = v.y;
            if (v.y > maxY) maxY = v.y;
        }

        Vector2 push = Vector2.zero;
        if (minX < min.x + margin) push.x = (min.x + margin) - minX;
        else if (maxX > max.x - margin) push.x = (max.x - margin) - maxX;

        if (minY < min.y + margin) push.y = (min.y + margin) - minY;
        else if (maxY > max.y - margin) push.y = (max.y - margin) - maxY;

        if (push.sqrMagnitude > 0.00001f)
        {
            TranslatePolygon(s.verts, push);
            s.centroid += push;
        }
    }

    private static void TranslatePolygon(List<Vector2> poly, Vector2 delta)
    {
        for (int i = 0; i < poly.Count; i++) poly[i] += delta;
    }

    private static void AddUniqueVertex(List<Vector2> list, Vector2 v)
    {
        if (list.Count > 0 && (list[list.Count - 1] - v).sqrMagnitude < 0.00001f) return;
        if (list.Count > 1 && (list[0] - v).sqrMagnitude < 0.00001f) return;
        list.Add(v);
    }

    private static void EnsureCCW(List<Vector2> poly)
    {
        if (SignedArea(poly) < 0f) poly.Reverse();
    }

    private static float SignedArea(List<Vector2> poly)
    {
        float sum = 0f;
        int n = poly.Count;
        for (int i = 0; i < n; i++)
        {
            Vector2 a = poly[i];
            Vector2 b = poly[(i + 1) % n];
            sum += (a.x * b.y - b.x * a.y);
        }
        return sum * 0.5f;
    }

    private static bool PointInConvexPolygon(Vector2 p, List<Vector2> poly)
    {
        int n = poly.Count;
        if (n < 3) return false;
        for (int i = 0; i < n; i++)
        {
            if (Cross(poly[i], poly[(i + 1) % n], p) < -0.0001f) return false;
        }
        return true;
    }

    private static float Cross(Vector2 o, Vector2 a, Vector2 b)
    {
        return (a.x - o.x) * (b.y - o.y) - (a.y - o.y) * (b.x - o.x);
    }

    private IEnumerator CaptureCleanScreenshot()
    {
        hideCursorPreview = true;
        UpdateHoverPreview();
        RebuildAllMeshes();
        yield return new WaitForEndOfFrame();

        string folder = Path.Combine(Application.dataPath, "..", "Screenshots");
        Directory.CreateDirectory(folder);
        string fileName = $"KOI_Zad1_{System.DateTime.Now:yyyyMMdd_HHmmss}.png";
        ScreenCapture.CaptureScreenshot(Path.Combine(folder, fileName));
        yield return new WaitForEndOfFrame();

        hideCursorPreview = false;
        UpdateHoverPreview();
        RebuildAllMeshes();
    }
}