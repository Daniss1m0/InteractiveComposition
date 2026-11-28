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

    [Header("Anchored Point Attraction (Hold LMB on Corner Point)")]
    [Tooltip("Радиус захвата угловой точки при наведении")]
    public float vertexHoverRadius = 0.25f;
    [Tooltip("Скорость плавного подтягивания очередного куска")]
    public float pullSpeed = 3.2f;
    [Tooltip("Короткая пауза перед началом движения следующего куска")]
    public float pauseBetweenAbsorptions = 0.14f;
    [Tooltip("Минимальный зазор между плоскостями в 2D")]
    public float minShardGap = 0.07f;

    private class Shard
    {
        public List<Vector2> verts = new List<Vector2>();
        public Vector2 centroid;
        public float area;
        public float radius;
        public float maxRadius;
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
    private bool hideCursorPreview = false;

    // Hover state
    private int hoveredVertexShard = -1;
    private int hoveredVertexIndex = -1;
    private int previewNextPullShard = -1;

    private int hoveredShardIndex = -1;
    private bool hasPreviewCut = false;
    private Vector2 previewCutA;
    private Vector2 previewCutB;

    // Anchored hold-attraction state
    private bool isHoldingAnchor = false;
    private int anchorShardIndex = -1;
    private int anchorVertexIndex = -1;
    private Vector2 anchorPos;
    private int activePullShardIndex = -1;
    private float nextPullReadyTime = 0f;

    // Плоские 2D-слои без теней и глубины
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
        ClearAllInteractionState();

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

    private void ClearAllInteractionState()
    {
        hoveredVertexShard = -1;
        hoveredVertexIndex = -1;
        previewNextPullShard = -1;
        hoveredShardIndex = -1;
        hasPreviewCut = false;

        isHoldingAnchor = false;
        anchorShardIndex = -1;
        anchorVertexIndex = -1;
        activePullShardIndex = -1;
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
        // 1) Зажатие на угловой точке -> фиксация точки и поочерёдное притяжение остальных плоскостей
        // 2) Клик по плоскости -> раскол по линии-прицелу
        if (Input.GetMouseButtonDown(0))
        {
            UpdateHoverState();

            if (shards.Count >= 2 && hoveredVertexShard >= 0)
            {
                isHoldingAnchor = true;
                anchorShardIndex = hoveredVertexShard;
                anchorVertexIndex = hoveredVertexIndex;
                anchorPos = shards[anchorShardIndex].verts[anchorVertexIndex];
                activePullShardIndex = SelectNextShardToPull(anchorShardIndex, anchorPos);
                nextPullReadyTime = Time.time;
                dirty = true;
            }
            else if (hoveredShardIndex >= 0 && hasPreviewCut)
            {
                TrySplitShard(hoveredShardIndex, mouseWorld);
                dirty = true;
            }
        }

        if (isHoldingAnchor && Input.GetMouseButton(0))
        {
            if (StepAnchorAttraction())
            {
                dirty = true;
            }
        }

        if (Input.GetMouseButtonUp(0))
        {
            if (isHoldingAnchor)
            {
                isHoldingAnchor = false;
                anchorShardIndex = -1;
                anchorVertexIndex = -1;
                activePullShardIndex = -1;
                dirty = true;
            }
        }

        if (dirty)
        {
            if (!isHoldingAnchor)
            {
                UpdateHoverState();
            }
            RebuildAllMeshes();
        }
    }

    // =========================================================================
    // HOVER & SEQUENTIAL ANCHORED ATTRACTION
    // =========================================================================

    private void UpdateHoverState()
    {
        hoveredVertexShard = -1;
        hoveredVertexIndex = -1;
        previewNextPullShard = -1;
        hoveredShardIndex = -1;
        hasPreviewCut = false;

        if (hideCursorPreview) return;

        // 1. Приоритет у угловых точек (если есть минимум 2 плоскости)
        if (shards.Count >= 2 && TryFindClosestVertex(mouseWorld, vertexHoverRadius, out int vShard, out int vIdx))
        {
            hoveredVertexShard = vShard;
            hoveredVertexIndex = vIdx;
            previewNextPullShard = SelectNextShardToPull(vShard, shards[vShard].verts[vIdx]);
            return;
        }

        // 2. Иначе проверяем наведение на плоскость для линии разреза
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

    private bool StepAnchorAttraction()
    {
        if (anchorShardIndex < 0 || anchorShardIndex >= shards.Count)
        {
            isHoldingAnchor = false;
            return false;
        }

        if (shards.Count < 2)
        {
            activePullShardIndex = -1;
            return false;
        }

        if (Time.time < nextPullReadyTime)
        {
            return false;
        }

        if (activePullShardIndex < 0 || activePullShardIndex >= shards.Count || activePullShardIndex == anchorShardIndex)
        {
            activePullShardIndex = SelectNextShardToPull(anchorShardIndex, anchorPos);
            if (activePullShardIndex < 0) return false;
        }

        Shard anchor = shards[anchorShardIndex];
        Shard incoming = shards[activePullShardIndex];

        // Направление прямо к ближайшему участку якорной плоскости (чтобы не кружить вокруг)
        FindClosestVertexPair(anchor.verts, incoming.verts, out Vector2 nearestOnAnchor, out Vector2 nearestOnIncoming, out float vertDist);

        Vector2 dirToEdge = nearestOnAnchor - nearestOnIncoming;
        Vector2 dirToCenter = anchor.centroid - incoming.centroid;
        Vector2 moveDir = dirToEdge.sqrMagnitude > 0.0025f
            ? (dirToEdge.normalized * 0.75f + (dirToCenter.sqrMagnitude > 0.0001f ? dirToCenter.normalized * 0.25f : Vector2.zero)).normalized
            : (dirToCenter.sqrMagnitude > 0.0001f ? dirToCenter.normalized : Vector2.right);

        float stepDist = pullSpeed * Time.deltaTime;
        if (vertDist > 0.02f)
        {
            stepDist = Mathf.Min(stepDist, vertDist + 0.03f);
        }

        Vector2 delta = moveDir * stepDist;
        TranslatePolygon(incoming.verts, delta);
        UpdateShardMetrics(incoming);

        // Проверяем контакт прямо до отрисовки — слияние происходит в момент касания граней без наложения!
        float contactMargin = Mathf.Max(0.025f, minShardGap * 0.45f);
        if (TryGetPolygonOverlap(anchor, incoming, contactMargin, out _))
        {
            FuseIntoAnchorShard(anchorShardIndex, activePullShardIndex);
            activePullShardIndex = -1;
            nextPullReadyTime = Time.time + pauseBetweenAbsorptions;
            return true;
        }

        // Пока входящий кусок едет к якорю, мягко раздвигаем остальные куски на его пути (якорь не двигается!)
        ResolveAllOverlaps(minShardGap, fixedShardIndex: anchorShardIndex, allowTouchA: anchorShardIndex, allowTouchB: activePullShardIndex);
        return true;
    }

    private int SelectNextShardToPull(int hostIndex, Vector2 hostAnchorPos)
    {
        if (hostIndex < 0 || hostIndex >= shards.Count || shards.Count < 2) return -1;

        Shard host = shards[hostIndex];
        int bestClearIdx = -1;
        float bestClearScore = float.MaxValue;
        int bestAnyIdx = -1;
        float bestAnyScore = float.MaxValue;

        for (int i = 0; i < shards.Count; i++)
        {
            if (i == hostIndex) continue;

            FindClosestVertexPair(host.verts, shards[i].verts, out Vector2 vHost, out Vector2 vOther, out float edgeDist);
            float anchorBias = Vector2.Distance(hostAnchorPos, vOther) * 0.22f;
            float score = edgeDist + anchorBias;

            if (score < bestAnyScore)
            {
                bestAnyScore = score;
                bestAnyIdx = i;
            }

            if (IsPathClear(vHost, vOther, hostIndex, i) && score < bestClearScore)
            {
                bestClearScore = score;
                bestClearIdx = i;
            }
        }

        return bestClearIdx >= 0 ? bestClearIdx : bestAnyIdx;
    }

    private bool TryFindClosestVertex(Vector2 queryPos, float maxRadius, out int bestShard, out int bestVert)
    {
        bestShard = -1;
        bestVert = -1;
        float bestSq = maxRadius * maxRadius;

        for (int sIdx = 0; sIdx < shards.Count; sIdx++)
        {
            List<Vector2> verts = shards[sIdx].verts;
            for (int v = 0; v < verts.Count; v++)
            {
                float dSq = (verts[v] - queryPos).sqrMagnitude;
                if (dSq < bestSq)
                {
                    bestSq = dSq;
                    bestShard = sIdx;
                    bestVert = v;
                }
            }
        }

        return bestShard >= 0;
    }

    private bool IsPathClear(Vector2 a, Vector2 b, int shardA, int shardB)
    {
        if ((b - a).sqrMagnitude < 0.0004f) return true;

        Vector2 p0 = Vector2.Lerp(a, b, 0.03f);
        Vector2 p1 = Vector2.Lerp(a, b, 0.97f);

        for (int i = 0; i < shards.Count; i++)
        {
            if (i == shardA || i == shardB) continue;
            if (SegmentIntersectsConvexPolygon(p0, p1, shards[i].verts))
            {
                return false;
            }
        }
        return true;
    }

    // =========================================================================
    // SPLITTING & ANCHOR-PINNED FUSION (ЗАЖАТАЯ ТОЧКА НЕ МЕНЯЕТСЯ)
    // =========================================================================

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

        if (TryBuildSplit(s.verts, origin, normal, out posPoly, out negPoly, out cutA, out cutB))
            return true;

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

    private bool TrySplitShard(int index, Vector2 clickPos)
    {
        Shard s = shards[index];

        if (!TryComputeValidSplit(s, clickPos, out List<Vector2> posPoly, out List<Vector2> negPoly, out Vector2 normal, out _, out _))
            return false;

        float halfGap = Mathf.Max(minShardGap * 0.65f, Mathf.Lerp(0.04f, 0.09f, Mathf.Clamp01(s.area / 12f)));
        TranslatePolygon(posPoly, normal * halfGap);
        TranslatePolygon(negPoly, -normal * halfGap);

        Shard shardA = CreateShard(posPoly, s.generation + 1, s.fusionCount, s.hueShift);
        Shard shardB = CreateShard(negPoly, s.generation + 1, s.fusionCount, s.hueShift);
        ClampShardInsideViewport(shardA);
        ClampShardInsideViewport(shardB);

        shards.RemoveAt(index);
        shards.Add(shardA);
        shards.Add(shardB);

        ResolveAllOverlaps(minShardGap, fixedShardIndex: -1);
        return true;
    }

    private void FuseIntoAnchorShard(int hostIdx, int incomingIdx)
    {
        if (hostIdx == incomingIdx || hostIdx < 0 || incomingIdx < 0 || hostIdx >= shards.Count || incomingIdx >= shards.Count)
            return;

        Shard sHost = shards[hostIdx];
        Shard sIn = shards[incomingIdx];

        float totalArea = Mathf.Max(sHost.area + sIn.area, 0.001f);
        float preservedArea = Mathf.Clamp(totalArea, 0.1f, initialMonolithArea * 1.04f);

        // Внешняя нормаль в зажатой точке: все остальные вершины новой фигуры держим строго позади неё,
        // чтобы зажатая точка гарантированно осталась углом новой плоскости и не была поглощена внутрь
        int pinnedIdx = FindClosestVertexIndex(sHost.verts, anchorPos);
        Vector2 nOut = ComputeVertexOutwardNormal(sHost.verts, pinnedIdx, sHost.centroid);
        float minDepth = Mathf.Clamp(Mathf.Sqrt(preservedArea) * 0.07f, 0.10f, 0.24f);

        List<Vector2> combined = new List<Vector2>(sHost.verts.Count + sIn.verts.Count);
        combined.Add(anchorPos);

        float rot = ((sHost.fusionCount + sIn.fusionCount) % 2 == 0 ? 1f : -1f) * 0.10f;

        for (int i = 0; i < sHost.verts.Count; i++)
        {
            if (i == pinnedIdx) continue;
            Vector2 p = RotateAround(sHost.verts[i], anchorPos, rot * 0.35f);
            p = KeepStrictlyBehindAnchor(p, anchorPos, nOut, minDepth);
            combined.Add(p);
        }

        for (int i = 0; i < sIn.verts.Count; i++)
        {
            Vector2 p = RotateAround(sIn.verts[i], sHost.centroid, -rot);
            p = KeepStrictlyBehindAnchor(p, anchorPos, nOut, minDepth);
            combined.Add(p);
        }

        List<Vector2> hull = ComputeConvexHull(combined);
        int targetVerts = 5 + ((sHost.fusionCount + sIn.fusionCount + 1) % 3); // 5, 6 или 7 граней
        SimplifyConvexPolygonProtected(hull, targetVerts, anchorPos);
        EnsureCCW(hull);

        // Масштабируем строго вокруг anchorPos -> площадь точная, а зажатая точка не сдвигается ни на пиксель!
        ScalePolygonToExactAreaAroundPivot(hull, anchorPos, preservedArea);

        // Если новая фигура касается края экрана — поджимаем только дальние вершины вдоль лучей от anchorPos
        if (RayClampPolygonInsideViewport(hull, anchorPos))
        {
            hull = ComputeConvexHull(hull);
            SimplifyConvexPolygonProtected(hull, targetVerts, anchorPos);
            EnsureCCW(hull);
        }

        // Явно фиксируем точные координаты зажатой вершины (без погрешностей float)
        int newPinnedIdx = FindClosestVertexIndex(hull, anchorPos);
        hull[newPinnedIdx] = anchorPos;

        int newGen = Mathf.Max(1, Mathf.Min(sHost.generation, sIn.generation));
        int newFusion = Mathf.Max(sHost.fusionCount, sIn.fusionCount) + 1;
        float newHue = (newFusion * 0.23f) % 1f;

        int removeHi = Mathf.Max(hostIdx, incomingIdx);
        int removeLo = Mathf.Min(hostIdx, incomingIdx);
        shards.RemoveAt(removeHi);
        shards.RemoveAt(removeLo);

        Shard fused = CreateShard(hull, newGen, newFusion, newHue);
        shards.Add(fused);

        anchorShardIndex = shards.Count - 1;
        anchorVertexIndex = FindClosestVertexIndex(fused.verts, anchorPos);

        // Раздвигаем остальные плоскости вокруг выросшего якоря, не сдвигая сам якорь!
        ResolveAllOverlaps(minShardGap, fixedShardIndex: anchorShardIndex);
    }

    private static Vector2 ComputeVertexOutwardNormal(List<Vector2> ccwPoly, int idx, Vector2 centroid)
    {
        int n = ccwPoly.Count;
        Vector2 prev = ccwPoly[(idx - 1 + n) % n];
        Vector2 curr = ccwPoly[idx];
        Vector2 next = ccwPoly[(idx + 1) % n];

        Vector2 e1 = curr - prev;
        Vector2 e2 = next - curr;

        // Для полигона CCW внешняя нормаль ребра (ex, ey) равна (ey, -ex)
        Vector2 n1 = e1.sqrMagnitude > 0.000001f ? new Vector2(e1.y, -e1.x).normalized : Vector2.zero;
        Vector2 n2 = e2.sqrMagnitude > 0.000001f ? new Vector2(e2.y, -e2.x).normalized : Vector2.zero;
        Vector2 sum = n1 + n2;

        if (sum.sqrMagnitude > 0.0001f) return sum.normalized;

        Vector2 fallback = curr - centroid;
        return fallback.sqrMagnitude > 0.0001f ? fallback.normalized : Vector2.up;
    }

    private static Vector2 KeepStrictlyBehindAnchor(Vector2 point, Vector2 anchor, Vector2 nOut, float minDepth)
    {
        float proj = Vector2.Dot(point - anchor, nOut);
        if (proj > -minDepth)
        {
            float excess = proj + minDepth;
            point -= nOut * (excess + Mathf.Max(0f, proj) * 0.35f);
        }
        return point;
    }

    private static void ScalePolygonToExactAreaAroundPivot(List<Vector2> poly, Vector2 pivot, float targetArea)
    {
        float currentArea = Mathf.Abs(SignedArea(poly));
        if (currentArea < 0.001f) return;

        float scale = Mathf.Sqrt(targetArea / currentArea);
        for (int i = 0; i < poly.Count; i++)
        {
            poly[i] = pivot + (poly[i] - pivot) * scale;
        }
    }

    private bool RayClampPolygonInsideViewport(List<Vector2> poly, Vector2 pivot)
    {
        float margin = 0.40f;
        Vector3 min = mainCam.ViewportToWorldPoint(new Vector3(0f, 0f, -mainCam.transform.position.z));
        Vector3 max = mainCam.ViewportToWorldPoint(new Vector3(1f, 1f, -mainCam.transform.position.z));

        float minX = min.x + margin;
        float maxX = max.x - margin;
        float minY = min.y + margin;
        float maxY = max.y - margin;

        bool clampedAny = false;
        for (int i = 0; i < poly.Count; i++)
        {
            Vector2 p = poly[i];
            if ((p - pivot).sqrMagnitude < 0.00001f) continue;

            Vector2 d = p - pivot;
            float t = 1f;

            if (d.x > 0.0001f && p.x > maxX) t = Mathf.Min(t, (maxX - pivot.x) / d.x);
            else if (d.x < -0.0001f && p.x < minX) t = Mathf.Min(t, (minX - pivot.x) / d.x);

            if (d.y > 0.0001f && p.y > maxY) t = Mathf.Min(t, (maxY - pivot.y) / d.y);
            else if (d.y < -0.0001f && p.y < minY) t = Mathf.Min(t, (minY - pivot.y) / d.y);

            if (t < 0.9999f)
            {
                poly[i] = pivot + d * Mathf.Clamp01(t);
                clampedAny = true;
            }
        }
        return clampedAny;
    }

    private static void SimplifyConvexPolygonProtected(List<Vector2> poly, int maxVerts, Vector2 protectedPoint)
    {
        while (poly.Count > maxVerts && poly.Count > 3)
        {
            int protectedIdx = FindClosestVertexIndex(poly, protectedPoint);
            int removeIdx = -1;
            float minTriArea = float.MaxValue;
            int n = poly.Count;

            for (int i = 0; i < n; i++)
            {
                if (i == protectedIdx) continue;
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

            if (removeIdx < 0) break;
            poly.RemoveAt(removeIdx);
        }
    }

    private static int FindClosestVertexIndex(List<Vector2> verts, Vector2 target)
    {
        int best = 0;
        float bestSq = float.MaxValue;
        for (int i = 0; i < verts.Count; i++)
        {
            float dSq = (verts[i] - target).sqrMagnitude;
            if (dSq < bestSq)
            {
                bestSq = dSq;
                best = i;
            }
        }
        return best;
    }

    // 2D-разделение многоугольников (SAT) с поддержкой неподвижного якоря
    private void ResolveAllOverlaps(float minGap, int fixedShardIndex, int allowTouchA = -1, int allowTouchB = -1)
    {
        int n = shards.Count;
        if (n < 2) return;

        for (int iter = 0; iter < 28; iter++)
        {
            bool anyOverlap = false;

            for (int i = 0; i < n; i++)
            {
                Shard sA = shards[i];
                for (int j = i + 1; j < n; j++)
                {
                    if ((i == allowTouchA && j == allowTouchB) || (i == allowTouchB && j == allowTouchA))
                        continue;

                    Shard sB = shards[j];

                    float maxDist = sA.maxRadius + sB.maxRadius + minGap;
                    if ((sA.centroid - sB.centroid).sqrMagnitude > maxDist * maxDist) continue;

                    if (TryGetPolygonOverlap(sA, sB, minGap, out Vector2 pushA))
                    {
                        anyOverlap = true;

                        float wA, wB;
                        if (i == fixedShardIndex)
                        {
                            wA = 0f; wB = 1f;
                        }
                        else if (j == fixedShardIndex)
                        {
                            wA = 1f; wB = 0f;
                        }
                        else if (i == allowTouchB)
                        {
                            wA = 0.18f; wB = 0.82f;
                        }
                        else if (j == allowTouchB)
                        {
                            wA = 0.82f; wB = 0.18f;
                        }
                        else
                        {
                            float total = Mathf.Max(sA.area + sB.area, 0.001f);
                            wA = Mathf.Clamp(sB.area / total, 0.25f, 0.75f);
                            wB = 1f - wA;
                        }

                        if (wA > 0f)
                        {
                            Vector2 deltaA = pushA * wA;
                            TranslatePolygon(sA.verts, deltaA);
                            sA.centroid += deltaA;
                            ClampShardInsideViewport(sA);
                        }

                        if (wB > 0f)
                        {
                            Vector2 deltaB = -pushA * wB;
                            TranslatePolygon(sB.verts, deltaB);
                            sB.centroid += deltaB;
                            ClampShardInsideViewport(sB);
                        }
                    }
                }
            }

            if (!anyOverlap) break;
        }
    }

    private static bool TryGetPolygonOverlap(Shard sA, Shard sB, float minGap, out Vector2 pushA)
    {
        pushA = Vector2.zero;
        float minOverlap = float.MaxValue;
        Vector2 bestAxis = Vector2.right;

        if (!TestSeparatingAxes(sA.verts, sB.verts, minGap, ref minOverlap, ref bestAxis))
            return false;
        if (!TestSeparatingAxes(sB.verts, sA.verts, minGap, ref minOverlap, ref bestAxis))
            return false;

        Vector2 centerDiff = sA.centroid - sB.centroid;
        if (centerDiff.sqrMagnitude > 0.00001f && Vector2.Dot(centerDiff, bestAxis) < 0f)
        {
            bestAxis = -bestAxis;
        }

        pushA = bestAxis * (minOverlap + 0.002f);
        return true;
    }

    private static bool TestSeparatingAxes(List<Vector2> axisPoly, List<Vector2> otherPoly, float minGap, ref float minOverlap, ref Vector2 bestAxis)
    {
        int count = axisPoly.Count;
        for (int i = 0; i < count; i++)
        {
            Vector2 edge = axisPoly[(i + 1) % count] - axisPoly[i];
            float lenSq = edge.sqrMagnitude;
            if (lenSq < 0.000001f) continue;

            Vector2 axis = new Vector2(-edge.y, edge.x) / Mathf.Sqrt(lenSq);

            ProjectPolygon(axisPoly, axis, out float minA, out float maxA);
            ProjectPolygon(otherPoly, axis, out float minB, out float maxB);

            float overlap = Mathf.Min(maxA, maxB) - Mathf.Max(minA, minB) + minGap;
            if (overlap <= 0f) return false;

            if (overlap < minOverlap)
            {
                minOverlap = overlap;
                bestAxis = axis;
            }
        }
        return true;
    }

    private static void ProjectPolygon(List<Vector2> poly, Vector2 axis, out float min, out float max)
    {
        float first = Vector2.Dot(poly[0], axis);
        min = first;
        max = first;
        for (int i = 1; i < poly.Count; i++)
        {
            float p = Vector2.Dot(poly[i], axis);
            if (p < min) min = p;
            if (p > max) max = p;
        }
    }

    // =========================================================================
    // RENDERING (Плоское 2D, 100% непрозрачные плоскости, акцент на якоре)
    // =========================================================================

    private void RebuildAllMeshes()
    {
        BuildPlanesMesh();
        BuildLinesMesh();
        BuildPointsMesh();
    }

    private void BuildPlanesMesh()
    {
        mVerts.Clear(); mTris.Clear(); mCols.Clear();

        for (int i = 0; i < shards.Count; i++)
        {
            Shard s = shards[i];

            bool isActivePair = !hideCursorPreview && isHoldingAnchor && (i == anchorShardIndex || i == activePullShardIndex);
            bool isHoverPair = !hideCursorPreview && !isHoldingAnchor && hoveredVertexShard >= 0
                && (i == hoveredVertexShard || i == previewNextPullShard);
            bool hovered = !hideCursorPreview && (isActivePair || isHoverPair || (!isHoldingAnchor && i == hoveredShardIndex));

            float areaFactor = Mathf.Clamp01((s.area - 0.3f) / 26f);
            GetShardPalette(s, areaFactor, hovered, isActivePair || isHoverPair, out Color baseDark, out Color baseLight, out Color rimColor);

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

            float rimWidth = isActivePair ? 0.042f : (hovered ? 0.034f : 0.022f);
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

        if (hideCursorPreview)
        {
            CommitMesh(linesMesh);
            return;
        }

        // 1. Линия-прицел разреза (при наведении на плоскость вне угловых точек)
        if (!isHoldingAnchor && hasPreviewCut)
        {
            AddSoftLine(previewCutA, previewCutB, 0.060f, Srgb(0.75f, 0.98f, 1.00f, 0.18f), 1.0f);
            AddSoftLine(previewCutA, previewCutB, 0.015f, Srgb(0.95f, 1.00f, 1.00f, 0.78f), 0.4f);
        }

        // 2. Линия притяжения от зажатой якорной точки к текущему подтягиваемому куску
        if (isHoldingAnchor && activePullShardIndex >= 0 && activePullShardIndex < shards.Count)
        {
            Shard incoming = shards[activePullShardIndex];
            int targetV = FindClosestVertexIndex(incoming.verts, anchorPos);
            Vector2 targetPos = incoming.verts[targetV];

            AddSoftLine(anchorPos, targetPos, 0.095f, Srgb(0.48f, 0.98f, 1.00f, 0.34f), 1.0f);
            AddSoftLine(anchorPos, targetPos, 0.024f, Srgb(0.96f, 1.00f, 1.00f, 0.94f), 0.45f);
        }
        // 3. Деликатное превью-намек при наведении на угловую точку (показывает, какой кусок пойдёт первым)
        else if (!isHoldingAnchor && hoveredVertexShard >= 0 && previewNextPullShard >= 0 && previewNextPullShard < shards.Count)
        {
            Vector2 srcPos = shards[hoveredVertexShard].verts[hoveredVertexIndex];
            Shard nextShard = shards[previewNextPullShard];
            int targetV = FindClosestVertexIndex(nextShard.verts, srcPos);
            Vector2 targetPos = nextShard.verts[targetV];

            AddSoftLine(srcPos, targetPos, 0.060f, Srgb(0.48f, 0.96f, 0.98f, 0.18f), 1.0f);
            AddSoftLine(srcPos, targetPos, 0.015f, Srgb(0.86f, 0.99f, 1.00f, 0.52f), 0.5f);
        }

        CommitMesh(linesMesh);
    }

    private void BuildPointsMesh()
    {
        mVerts.Clear(); mTris.Clear(); mCols.Clear();

        int pullTargetVert = -1;
        if (!hideCursorPreview && isHoldingAnchor && activePullShardIndex >= 0 && activePullShardIndex < shards.Count)
        {
            pullTargetVert = FindClosestVertexIndex(shards[activePullShardIndex].verts, anchorPos);
        }

        for (int i = 0; i < shards.Count; i++)
        {
            Shard s = shards[i];
            bool shardHovered = !hideCursorPreview && (!isHoldingAnchor && i == hoveredShardIndex);
            float sizeScale = Mathf.Lerp(0.72f, 1.0f, Mathf.Clamp01(s.inradius / 0.32f));

            for (int v = 0; v < s.verts.Count; v++)
            {
                Vector2 pos = s.verts[v];

                bool isPinnedAnchor = !hideCursorPreview && isHoldingAnchor && (i == anchorShardIndex && v == anchorVertexIndex);
                bool isHoveredVertex = !hideCursorPreview && !isHoldingAnchor && (i == hoveredVertexShard && v == hoveredVertexIndex);
                bool isPullTarget = !hideCursorPreview && isHoldingAnchor && (i == activePullShardIndex && v == pullTargetVert);

                float dotSize = (shardHovered ? 0.040f : 0.033f) * sizeScale;
                Color glowCol = Srgb(0.45f, 0.96f, 0.96f, shardHovered ? 0.34f : 0.22f);
                Color coreCol = Srgb(0.92f, 1.00f, 1.00f, shardHovered ? 0.96f : 0.86f);

                if (isPinnedAnchor)
                {
                    dotSize = 0.058f;
                    glowCol = Srgb(0.55f, 1.00f, 1.00f, 0.55f);
                    coreCol = Srgb(1.00f, 1.00f, 1.00f, 1.00f);
                    // Двойное кольцо чётко показывает, что точка зафиксирована как якорь
                    AddSoftRing(pos, 0.145f, 0.022f, Srgb(0.95f, 1.00f, 1.00f, 0.95f), 26);
                    AddSoftRing(pos, 0.215f, 0.014f, Srgb(0.55f, 0.98f, 1.00f, 0.42f), 26);
                }
                else if (isHoveredVertex)
                {
                    dotSize = 0.052f;
                    glowCol = Srgb(0.55f, 1.00f, 1.00f, 0.46f);
                    coreCol = Srgb(1.00f, 1.00f, 1.00f, 1.00f);
                    AddSoftRing(pos, 0.130f, 0.018f, Srgb(0.88f, 1.00f, 1.00f, 0.84f), 24);
                }
                else if (isPullTarget)
                {
                    dotSize = 0.046f;
                    glowCol = Srgb(0.55f, 1.00f, 1.00f, 0.42f);
                    coreCol = Srgb(1.00f, 1.00f, 1.00f, 1.00f);
                    AddSoftRing(pos, 0.105f, 0.015f, Srgb(0.80f, 0.99f, 1.00f, 0.72f), 20);
                }

                AddGlowCircle(pos, dotSize * 2.7f, glowCol, 18);
                AddCrispCircle(pos, dotSize, coreCol, 18);
            }
        }

        // Точки на кромках плоскости в местах входа/выхода линии-прицела
        if (!hideCursorPreview && !isHoldingAnchor && hasPreviewCut)
        {
            AddGlowCircle(previewCutA, 0.095f, Srgb(0.65f, 1.0f, 1.0f, 0.36f), 16);
            AddCrispCircle(previewCutA, 0.036f, Srgb(1.0f, 1.0f, 1.0f, 0.98f), 16);

            AddGlowCircle(previewCutB, 0.095f, Srgb(0.65f, 1.0f, 1.0f, 0.36f), 16);
            AddCrispCircle(previewCutB, 0.036f, Srgb(1.0f, 1.0f, 1.0f, 0.98f), 16);
        }

        CommitMesh(pointsMesh);
    }

    private void GetShardPalette(Shard s, float areaFactor, bool hovered, bool activeHighlight, out Color darkCol, out Color lightCol, out Color rimCol)
    {
        float shift = Mathf.Sin(s.hueShift * Mathf.PI * 2f) * 0.5f + 0.5f;

        // Строго непрозрачные цвета (alpha = 1.0f) — никакого просвечивания слоёв
        Color largeDark  = Color.Lerp(Srgb(0.06f, 0.26f, 0.35f, 1.0f), Srgb(0.09f, 0.21f, 0.42f, 1.0f), shift);
        Color largeLight = Color.Lerp(Srgb(0.14f, 0.54f, 0.60f, 1.0f), Srgb(0.18f, 0.50f, 0.72f, 1.0f), shift);

        Color smallDark  = Color.Lerp(Srgb(0.09f, 0.44f, 0.52f, 1.0f), Srgb(0.12f, 0.36f, 0.60f, 1.0f), shift);
        Color smallLight = Color.Lerp(Srgb(0.24f, 0.78f, 0.78f, 1.0f), Srgb(0.30f, 0.72f, 0.88f, 1.0f), shift);

        darkCol  = Color.Lerp(smallDark, largeDark, areaFactor);
        lightCol = Color.Lerp(smallLight, largeLight, areaFactor);

        if (activeHighlight)
        {
            darkCol  = Color.Lerp(darkCol, Srgb(0.65f, 0.98f, 1.00f, 1.0f), 0.14f);
            lightCol = Color.Lerp(lightCol, Srgb(0.85f, 1.00f, 1.00f, 1.0f), 0.20f);
            rimCol   = Srgb(0.92f, 1.00f, 1.00f, 0.98f);
        }
        else if (hovered)
        {
            darkCol  = Color.Lerp(darkCol, Color.white, 0.06f);
            lightCol = Color.Lerp(lightCol, Color.white, 0.12f);
            rimCol   = Srgb(0.80f, 0.99f, 1.00f, 0.90f);
        }
        else
        {
            rimCol   = Srgb(0.56f, 0.92f, 0.94f, 0.64f);
        }

        darkCol.a = 1f;
        lightCol.a = 1f;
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

    private void AddSoftRing(Vector2 center, float radius, float thickness, Color color, int segments)
    {
        float halfT = thickness * 0.5f;
        float rInner = Mathf.Max(0.005f, radius - halfT);
        float rOuter = radius + halfT;
        Color transparent = new Color(color.r, color.g, color.b, 0f);

        float step = Mathf.PI * 2f / segments;
        for (int i = 0; i < segments; i++)
        {
            float a0 = i * step;
            float a1 = (i + 1) * step;
            Vector2 d0 = new Vector2(Mathf.Cos(a0), Mathf.Sin(a0));
            Vector2 d1 = new Vector2(Mathf.Cos(a1), Mathf.Sin(a1));

            int v = mVerts.Count;
            mVerts.Add(center + d0 * rInner); mCols.Add(transparent);
            mVerts.Add(center + d0 * radius); mCols.Add(color);
            mVerts.Add(center + d0 * rOuter); mCols.Add(transparent);

            mVerts.Add(center + d1 * rInner); mCols.Add(transparent);
            mVerts.Add(center + d1 * radius); mCols.Add(color);
            mVerts.Add(center + d1 * rOuter); mCols.Add(transparent);

            mTris.Add(v + 0); mTris.Add(v + 1); mTris.Add(v + 4);
            mTris.Add(v + 0); mTris.Add(v + 4); mTris.Add(v + 3);
            mTris.Add(v + 1); mTris.Add(v + 2); mTris.Add(v + 5);
            mTris.Add(v + 1); mTris.Add(v + 5); mTris.Add(v + 4);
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

    private static void FindClosestVertexPair(List<Vector2> polyA, List<Vector2> polyB, out Vector2 bestA, out Vector2 bestB, out float bestDist)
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

    private static bool SegmentIntersectsConvexPolygon(Vector2 p0, Vector2 p1, List<Vector2> poly)
    {
        if (PointInConvexPolygon(p0, poly) || PointInConvexPolygon(p1, poly))
            return true;

        int n = poly.Count;
        for (int i = 0; i < n; i++)
        {
            if (SegmentsIntersect(p0, p1, poly[i], poly[(i + 1) % n]))
                return true;
        }
        return false;
    }

    private static bool SegmentsIntersect(Vector2 a, Vector2 b, Vector2 c, Vector2 d)
    {
        float d1 = Cross(c, d, a);
        float d2 = Cross(c, d, b);
        float d3 = Cross(a, b, c);
        float d4 = Cross(a, b, d);

        if (((d1 > 0f && d2 < 0f) || (d1 < 0f && d2 > 0f)) &&
            ((d3 > 0f && d4 < 0f) || (d3 < 0f && d4 > 0f)))
        {
            return true;
        }
        return false;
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

        float maxSq = 0f;
        for (int i = 0; i < s.verts.Count; i++)
        {
            float dSq = (s.verts[i] - s.centroid).sqrMagnitude;
            if (dSq > maxSq) maxSq = dSq;
        }
        s.maxRadius = Mathf.Sqrt(maxSq);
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
        UpdateHoverState();
        RebuildAllMeshes();
        yield return new WaitForEndOfFrame();

        string folder = Path.Combine(Application.dataPath, "..", "Screenshots");
        Directory.CreateDirectory(folder);
        string fileName = $"KOI_Zad1_{System.DateTime.Now:yyyyMMdd_HHmmss}.png";
        ScreenCapture.CaptureScreenshot(Path.Combine(folder, fileName));
        yield return new WaitForEndOfFrame();

        hideCursorPreview = false;
        UpdateHoverState();
        RebuildAllMeshes();
    }
}