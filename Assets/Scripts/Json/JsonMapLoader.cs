using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Networking;

/// <summary>
/// 从 JSON 二维数组生成仓库地图。
///
/// 数字约定：
///   0  = 空格
///   1  = 地面，也用于自动铺在物体下方
///   99 = 多格物体的后续占位格，只铺地面
///   其他正整数 = 物体锚点，铺地后生成对应 Prefab
///
/// JSON 的行沿本地 -Z 方向，列沿本地 +X 方向。
/// 多格物体以编号格为锚点，其他占用格写 99。Footprint 定义默认朝向的占地，
/// 旋转锚点周围的 99 可以让物体转向。物体默认放在占地区域的中心。
/// </summary>
[DisallowMultipleComponent]
public class JsonMapLoader : MonoBehaviour
{
    private const int GroundId = 1;
    private const int ContinuationId = 99;

    public enum JsonSource
    {
        StreamingAssets,
        TextAsset
    }

    [Serializable]
    public class TilePrefabMapping
    {
        [Tooltip("JSON 中使用的编号。1 用于地面，0 和 99 不能配置。")]
        [Min(1)] public int Id = 1;

        [Tooltip("仅用于 Inspector 和报错信息。")]
        public string DisplayName = "地面";

        [Tooltip("这个编号要生成的 Prefab。")]
        public GameObject Prefab;

        [Tooltip("默认朝向的占地尺寸：X 是向右的列数，Y 是向下的行数。横向双格货架填 (2, 1)。")]
        public Vector2Int Footprint = Vector2Int.one;

        [Tooltip("默认朝向的位置偏移，会跟随物体一起转向。")]
        public Vector3 PositionOffset;

        [Tooltip("Prefab 默认朝向的本地旋转，其上再叠加由 99 推断的转角。")]
        public Vector3 RotationEuler;

        [Tooltip("勾选后放在整个占地区域中心；取消后放在编号格中心。")]
        public bool CenterOnFootprint = true;
    }

    private readonly struct GridPlacement
    {
        public readonly TilePrefabMapping Mapping;
        public readonly Vector2Int Anchor;
        public readonly Vector2Int Min;
        public readonly Vector2Int Max;
        public readonly int QuarterTurns;

        public GridPlacement(TilePrefabMapping mapping, Vector2Int anchor, int quarterTurns,
                             bool singleCell = false)
        {
            Mapping = mapping;
            Anchor = anchor;
            QuarterTurns = quarterTurns;

            int x = singleCell ? 0 : Mathf.Max(1, mapping.Footprint.x) - 1;
            int y = singleCell ? 0 : Mathf.Max(1, mapping.Footprint.y) - 1;
            // 行沿 -Z 方向，因此 Unity 的 +90° Y 旋转将 +X 转向下一行。
            Vector2Int diagonal;
            switch (quarterTurns)
            {
                case 1: diagonal = new Vector2Int(-y, x); break;
                case 2: diagonal = new Vector2Int(-x, -y); break;
                case 3: diagonal = new Vector2Int(y, -x); break;
                default: diagonal = new Vector2Int(x, y); break;
            }

            Vector2Int oppositeCorner = anchor + diagonal;
            Min = Vector2Int.Min(anchor, oppositeCorner);
            Max = Vector2Int.Max(anchor, oppositeCorner);
        }
    }

    [Serializable]
    private class MapJsonHeader
    {
        public string mapName;
        public float cellSize;
        public Vector3 origin;
    }

    [Header("JSON 来源")]
    [SerializeField] private JsonSource jsonSource = JsonSource.StreamingAssets;

    [Tooltip("相对于 Assets/StreamingAssets 的路径。默认模板位于 Maps/WarehouseMap.json。")]
    [SerializeField] private string streamingAssetsRelativePath = "Maps/WarehouseMap.json";

    [Tooltip("Json Source 选择 TextAsset 时，从这里读取。")]
    [SerializeField] private TextAsset mapJsonAsset;

    [Header("生成设置")]
    [Tooltip("JSON 未提供有效 cellSize 时使用的格子边长（Unity 世界单位）。")]
    [Min(0.01f)] [SerializeField] private float fallbackCellSize = 1f;

    [Tooltip("生成根节点的父物体；留空时使用当前 JsonMapLoader 物体。")]
    [SerializeField] private Transform generatedRootParent;

    [Tooltip("进入 Play 模式时自动读取 JSON 并生成地图。")]
    [SerializeField] private bool loadOnStart = true;

    [Tooltip("重新生成前销毁上一张地图。")]
    [SerializeField] private bool replaceExistingMap = true;

    [Tooltip("多格物体的后续格必须是 99。建议保持勾选。")]
    [SerializeField] private bool requireContinuation99 = true;

    [Tooltip("勾选后，发现未知编号、越界、重叠或孤立 99 时停止生成；取消后只警告。")]
    [SerializeField] private bool strictValidation = true;

    [Header("编号到 Prefab 的映射")]
    [SerializeField] private TilePrefabMapping[] tileMappings =
    {
        new TilePrefabMapping
        {
            Id = GroundId,
            DisplayName = "地面",
            Footprint = Vector2Int.one
        },
        new TilePrefabMapping
        {
            Id = 2,
            DisplayName = "货架",
            Footprint = new Vector2Int(2, 1)
        },
        new TilePrefabMapping
        {
            Id = 3,
            DisplayName = "出货口",
            Footprint = Vector2Int.one
        }
    };

    private Coroutine loadRoutine;
    private Transform generatedRoot;

    public bool IsLoaded => generatedRoot != null;
    public Transform GeneratedRoot => generatedRoot;
    public string LoadedMapName { get; private set; }

    /// <summary>地图成功生成后触发，参数为本加载器。</summary>
    public event Action<JsonMapLoader> MapGenerated;

    /// <summary>已生成的地图被销毁后触发，参数为本加载器。</summary>
    public event Action<JsonMapLoader> MapDestroyed;

    private void Start()
    {
        if (loadOnStart)
            GenerateMap();
    }

    private void OnDestroy()
    {
        DestroyGeneratedMap();
    }

    /// <summary>
    /// 游戏管理器可在一局开始时调用；也可直接绑定到 Button / UnityEvent。
    /// </summary>
    public void StartGame()
    {
        GenerateMap();
    }

    /// <summary>
    /// 游戏管理器可在一局结束时调用；场景卸载时也会由 OnDestroy 自动清理。
    /// </summary>
    public void EndGame()
    {
        DestroyGeneratedMap();
    }

    /// <summary>按 Inspector 中配置的来源读取 JSON 并生成地图。</summary>
    public void GenerateMap()
    {
        if (!Application.isPlaying)
        {
            Debug.LogWarning("[JsonMapLoader] 地图运行时生成，请进入 Play 模式后调用。", this);
            return;
        }

        if (loadRoutine != null)
            StopCoroutine(loadRoutine);

        loadRoutine = StartCoroutine(LoadAndGenerateRoutine());
    }

    /// <summary>
    /// 直接使用一段 JSON 生成地图，便于网络关卡、存档系统或测试代码调用。
    /// 成功返回 true。
    /// </summary>
    public bool GenerateFromJson(string json)
    {
        // 外部在异步读取尚未结束时直接提供 JSON，应以这次调用为准。
        // LoadAndGenerateRoutine 在调用本方法前会先把 loadRoutine 置空，因此不会停掉自己。
        if (loadRoutine != null)
        {
            StopCoroutine(loadRoutine);
            loadRoutine = null;
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            Debug.LogError("[JsonMapLoader] JSON 内容为空，无法生成地图。", this);
            return false;
        }

        if (generatedRoot != null && !replaceExistingMap)
        {
            Debug.LogWarning("[JsonMapLoader] 地图已经存在，Replace Existing Map 未勾选。", this);
            return false;
        }

        MapJsonHeader header;
        int[][] grid;

        try
        {
            header = JsonUtility.FromJson<MapJsonHeader>(json) ?? new MapJsonHeader();
            grid = MapGridJsonParser.ParseGrid(json);
        }
        catch (Exception exception)
        {
            Debug.LogError($"[JsonMapLoader] JSON 解析失败：{exception.Message}", this);
            return false;
        }

        if (!TryBuildMappingLookup(out Dictionary<int, TilePrefabMapping> lookup,
                                   out List<string> mappingErrors))
        {
            LogValidationMessages(mappingErrors);
            if (strictValidation)
                return false;
        }

        List<string> gridErrors = PlanGrid(grid, lookup, out List<GridPlacement> placements,
                                           out List<Vector2Int> automaticGroundCells);
        if (gridErrors.Count > 0 && !requireContinuation99)
        {
            // 旧地图允许用 0 填充占地。如果推断失败，再试整张地图的默认朝向。
            List<string> defaultErrors = PlanGrid(grid, lookup, out List<GridPlacement> defaultPlacements,
                                                  out List<Vector2Int> defaultGroundCells, useDefaultOrientation: true);
            if (defaultErrors.Count == 0)
            {
                gridErrors = defaultErrors;
                placements = defaultPlacements;
                automaticGroundCells = defaultGroundCells;
            }
        }

        if (gridErrors.Count > 0)
        {
            LogValidationMessages(gridErrors);
            if (strictValidation)
                return false;
        }

        lookup.TryGetValue(GroundId, out TilePrefabMapping ground);
        bool canSpawnGround = ground != null && ground.Prefab != null;
        if (automaticGroundCells.Count > 0 && !canSpawnGround)
        {
            Debug.LogError("[JsonMapLoader] 请在 Tile Mappings 中为编号 1 指定地面 Prefab。", this);
            return false;
        }

        if (generatedRoot != null)
            DestroyGeneratedMap();

        float cellSize = header.cellSize > 0f
            ? header.cellSize
            : Mathf.Max(0.01f, fallbackCellSize);

        string mapName = string.IsNullOrWhiteSpace(header.mapName)
            ? "UnnamedMap"
            : header.mapName.Trim();

        Transform parent = generatedRootParent != null ? generatedRootParent : transform;
        var rootObject = new GameObject($"GeneratedMap_{mapName}");
        generatedRoot = rootObject.transform;
        generatedRoot.SetParent(parent, false);
        generatedRoot.localPosition = header.origin;
        generatedRoot.localRotation = Quaternion.identity;

        int instanceCount = 0;
        if (canSpawnGround)
        {
            foreach (GridPlacement placement in placements)
            {
                if (placement.Mapping.Id == GroundId)
                {
                    SpawnTile(placement, cellSize);
                    instanceCount++;
                }
            }

            foreach (Vector2Int cell in automaticGroundCells)
            {
                SpawnTile(new GridPlacement(ground, cell, 0, singleCell: true), cellSize);
                instanceCount++;
            }
        }

        foreach (GridPlacement placement in placements)
        {
            if (placement.Mapping.Id == GroundId || placement.Mapping.Prefab == null)
                continue;

            SpawnTile(placement, cellSize);
            instanceCount++;
        }

        LoadedMapName = mapName;
        Debug.Log(
            $"[JsonMapLoader] 地图“{mapName}”生成完成：{grid[0].Length}×{grid.Length} 格，" +
            $"共 {instanceCount} 个物体。",
            this);
        MapGenerated?.Invoke(this);
        return true;
    }

    private void SpawnTile(GridPlacement placement, float cellSize)
    {
        TilePrefabMapping mapping = placement.Mapping;
        Vector2 center = mapping.CenterOnFootprint
            ? ((Vector2)placement.Min + (Vector2)placement.Max) * 0.5f
            : (Vector2)placement.Anchor;
        Quaternion turn = Quaternion.AngleAxis(placement.QuarterTurns * 90f, Vector3.up);
        Vector3 localPosition = new Vector3(center.x * cellSize, 0f, -center.y * cellSize)
            + turn * mapping.PositionOffset;
        GameObject instance = Instantiate(mapping.Prefab, generatedRoot, false);
        instance.name = $"{mapping.Prefab.name}_r{placement.Anchor.y + 1}_c{placement.Anchor.x + 1}";
        instance.transform.localPosition = localPosition;
        instance.transform.localRotation = turn * Quaternion.Euler(mapping.RotationEuler);
    }

    /// <summary>销毁本加载器生成的整张地图。</summary>
    public void DestroyGeneratedMap()
    {
        if (loadRoutine != null)
        {
            StopCoroutine(loadRoutine);
            loadRoutine = null;
        }

        if (generatedRoot == null)
            return;

        GameObject rootObject = generatedRoot.gameObject;
        generatedRoot = null;
        LoadedMapName = null;

        // Destroy 会延迟到帧末；先隐藏可以避免同一帧重开时短暂出现两张地图。
        rootObject.SetActive(false);
        if (Application.isPlaying)
            Destroy(rootObject);
        else
            DestroyImmediate(rootObject);

        MapDestroyed?.Invoke(this);
    }

    private IEnumerator LoadAndGenerateRoutine()
    {
        string json = null;

        if (jsonSource == JsonSource.TextAsset)
        {
            if (mapJsonAsset == null)
            {
                Debug.LogError("[JsonMapLoader] Json Source 是 TextAsset，但没有指定 Map Json Asset。", this);
                loadRoutine = null;
                yield break;
            }

            json = mapJsonAsset.text;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(streamingAssetsRelativePath))
            {
                Debug.LogError("[JsonMapLoader] Streaming Assets Relative Path 不能为空。", this);
                loadRoutine = null;
                yield break;
            }

            string relativePath = streamingAssetsRelativePath
                .TrimStart('/', '\\')
                .Replace('\\', '/');
            string fullPath = Path.Combine(Application.streamingAssetsPath, relativePath)
                .Replace('\\', '/');
            string uri = fullPath.Contains("://") || fullPath.StartsWith("jar:", StringComparison.OrdinalIgnoreCase)
                ? fullPath
                : new Uri(fullPath).AbsoluteUri;

            using (UnityWebRequest request = UnityWebRequest.Get(uri))
            {
                yield return request.SendWebRequest();

                if (request.result != UnityWebRequest.Result.Success)
                {
                    Debug.LogError(
                        $"[JsonMapLoader] 读取地图 JSON 失败：{fullPath}\n{request.error}", this);
                    loadRoutine = null;
                    yield break;
                }

                json = request.downloadHandler.text;
            }
        }

        loadRoutine = null;
        GenerateFromJson(json);
    }

    private bool TryBuildMappingLookup(
        out Dictionary<int, TilePrefabMapping> lookup,
        out List<string> errors)
    {
        lookup = new Dictionary<int, TilePrefabMapping>();
        errors = new List<string>();

        if (tileMappings == null || tileMappings.Length == 0)
        {
            errors.Add("Tile Mappings 为空，至少需要配置一个编号和 Prefab。");
            return false;
        }

        for (int index = 0; index < tileMappings.Length; index++)
        {
            TilePrefabMapping mapping = tileMappings[index];
            string label = $"Tile Mappings 第 {index + 1} 项";

            if (mapping == null)
            {
                errors.Add($"{label}为空。");
                continue;
            }

            if (mapping.Id <= 0 || mapping.Id == ContinuationId)
            {
                errors.Add($"{label}使用了保留或无效编号 {mapping.Id}（0 和 99 不能配置）。");
                continue;
            }

            if (lookup.ContainsKey(mapping.Id))
            {
                errors.Add($"编号 {mapping.Id} 重复配置。");
                continue;
            }

            if (mapping.Prefab == null)
                errors.Add($"编号 {mapping.Id}（{MappingName(mapping)}）没有指定 Prefab。");

            if (mapping.Footprint.x < 1 || mapping.Footprint.y < 1)
            {
                errors.Add(
                    $"编号 {mapping.Id}（{MappingName(mapping)}）的 Footprint 必须大于等于 (1, 1)，" +
                    $"当前为 {mapping.Footprint}。");
            }

            lookup.Add(mapping.Id, mapping);
        }

        return errors.Count == 0;
    }

    private List<string> PlanGrid(
        int[][] grid,
        Dictionary<int, TilePrefabMapping> lookup,
        out List<GridPlacement> placements,
        out List<Vector2Int> automaticGroundCells,
        bool useDefaultOrientation = false)
    {
        var errors = new List<string>();
        placements = new List<GridPlacement>();
        automaticGroundCells = new List<Vector2Int>();
        int rows = grid.Length;
        int columns = grid[0].Length;
        var claimed = new bool[rows, columns];
        var pending = new List<List<GridPlacement>>();

        for (int row = 0; row < rows; row++)
        {
            for (int column = 0; column < columns; column++)
            {
                int id = grid[row][column];
                if (id == 0 || id == ContinuationId)
                    continue;

                if (!lookup.TryGetValue(id, out TilePrefabMapping mapping))
                {
                    errors.Add($"grid 第 {row + 1} 行、第 {column + 1} 列使用了未知编号 {id}。");
                    continue;
                }

                var anchor = new Vector2Int(column, row);
                var initial = new GridPlacement(mapping, anchor, 0);
                if (useDefaultOrientation || mapping.Id == GroundId || initial.Min == initial.Max)
                {
                    if (!MatchesGrid(grid, initial, allowEmpty: !requireContinuation99))
                        errors.Add($"{DescribeAnchor(initial)} 的占地越界或缺少 99。");
                    else if (!IsUnclaimed(initial, claimed))
                        errors.Add($"{DescribeAnchor(initial)} 的占位与其他物体重叠。");
                    else
                        ClaimPlacement(initial, claimed, placements);
                    continue;
                }

                var candidates = new List<GridPlacement>(4);
                for (int turn = 0; turn < 4; turn++)
                {
                    var candidate = new GridPlacement(mapping, anchor, turn);
                    if (MatchesGrid(grid, candidate, allowEmpty: false))
                        candidates.Add(candidate);
                }

                if (candidates.Count == 0 && !requireContinuation99 &&
                    MatchesGrid(grid, initial, allowEmpty: true))
                    candidates.Add(initial);

                if (candidates.Count == 0)
                    errors.Add($"{DescribeAnchor(initial)} 的 Footprint {mapping.Footprint} 在四个方向都找不到完整占地。请检查 99 和地图边界。");
                else
                    pending.Add(candidates);
            }
        }

        ResolvePlacements(pending, claimed, placements, errors);
        placements.Sort((left, right) => left.Anchor.y == right.Anchor.y
            ? left.Anchor.x.CompareTo(right.Anchor.x)
            : left.Anchor.y.CompareTo(right.Anchor.y));

        foreach (GridPlacement placement in placements)
        {
            if (placement.Mapping.Id == GroundId || placement.Mapping.Prefab == null)
                continue;

            for (int row = placement.Min.y; row <= placement.Max.y; row++)
                for (int column = placement.Min.x; column <= placement.Max.x; column++)
                    automaticGroundCells.Add(new Vector2Int(column, row));
        }

        for (int row = 0; row < rows; row++)
        {
            for (int column = 0; column < columns; column++)
            {
                if (grid[row][column] == ContinuationId && !claimed[row, column])
                    errors.Add($"grid 第 {row + 1} 行、第 {column + 1} 列的 99 没有被任何多格物体占用。");
            }
        }

        return errors;
    }

    private static bool MatchesGrid(int[][] grid, GridPlacement placement, bool allowEmpty)
    {
        if (placement.Min.x < 0 || placement.Min.y < 0 ||
            placement.Max.y >= grid.Length || placement.Max.x >= grid[0].Length)
            return false;

        for (int row = placement.Min.y; row <= placement.Max.y; row++)
        {
            for (int column = placement.Min.x; column <= placement.Max.x; column++)
            {
                if (row == placement.Anchor.y && column == placement.Anchor.x)
                    continue;

                int cell = grid[row][column];
                if (cell != ContinuationId && !(allowEmpty && cell == 0))
                    return false;
            }
        }

        return true;
    }

    private static void ResolvePlacements(List<List<GridPlacement>> pending, bool[,] claimed,
                                          List<GridPlacement> placements, List<string> errors)
    {
        // 先分配只有一个方向的物体，再排除它们占用的 99。
        bool progressed;
        do
        {
            progressed = false;
            for (int index = pending.Count - 1; index >= 0; index--)
            {
                List<GridPlacement> candidates = pending[index];
                GridPlacement anchor = candidates[0];
                candidates.RemoveAll(candidate => !IsUnclaimed(candidate, claimed));

                if (candidates.Count == 0)
                    errors.Add($"{DescribeAnchor(anchor)} 的占位与其他物体重叠。");
                else if (candidates.Count == 1)
                    ClaimPlacement(candidates[0], claimed, placements);
                else
                    continue;

                pending.RemoveAt(index);
                progressed = true;
            }
        } while (progressed && pending.Count > 0);

        if (pending.Count == 0)
            return;

        // 旧地图的编号格在默认方向的起点。整组都能用默认方向时沿用原摆法。
        var trial = (bool[,])claimed.Clone();
        var defaults = new List<GridPlacement>(pending.Count);
        foreach (List<GridPlacement> candidates in pending)
        {
            int index = candidates.FindIndex(candidate => candidate.QuarterTurns == 0);
            if (index < 0 || !IsUnclaimed(candidates[index], trial))
                break;

            ClaimPlacement(candidates[index], trial, defaults);
        }

        if (defaults.Count == pending.Count)
        {
            foreach (GridPlacement placement in defaults)
                ClaimPlacement(placement, claimed, placements);
            return;
        }

        foreach (List<GridPlacement> candidates in pending)
            errors.Add($"{DescribeAnchor(candidates[0])} 无法唯一判断朝向，请调整附近的 99，让它们只属于一个物体。");
    }

    private static bool IsUnclaimed(GridPlacement placement, bool[,] claimed)
    {
        for (int row = placement.Min.y; row <= placement.Max.y; row++)
            for (int column = placement.Min.x; column <= placement.Max.x; column++)
                if (claimed[row, column])
                    return false;

        return true;
    }

    private static void ClaimPlacement(GridPlacement placement, bool[,] claimed, List<GridPlacement> placements)
    {
        for (int row = placement.Min.y; row <= placement.Max.y; row++)
            for (int column = placement.Min.x; column <= placement.Max.x; column++)
                claimed[row, column] = true;

        placements.Add(placement);
    }

    private static string DescribeAnchor(GridPlacement placement)
    {
        return $"第 {placement.Anchor.y + 1} 行、第 {placement.Anchor.x + 1} 列的编号 {placement.Mapping.Id}（{MappingName(placement.Mapping)}）";
    }

    private void LogValidationMessages(List<string> messages)
    {
        for (int i = 0; i < messages.Count; i++)
        {
            if (strictValidation)
                Debug.LogError($"[JsonMapLoader] {messages[i]}", this);
            else
                Debug.LogWarning($"[JsonMapLoader] {messages[i]}", this);
        }
    }

    private static string MappingName(TilePrefabMapping mapping)
    {
        return string.IsNullOrWhiteSpace(mapping.DisplayName)
            ? "未命名"
            : mapping.DisplayName.Trim();
    }
}
