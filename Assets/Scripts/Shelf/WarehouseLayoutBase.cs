using System.Collections.Generic;
using UnityEngine;

public class WarehouseLayoutBase : MonoBehaviour
{
    [Header("Warehouse UI Layout Container")]
    [SerializeField] protected Transform warehouseScrollViewContent;
    [SerializeField] protected ShelfRowUI shelfRowPrefab;

    protected RectTransform contentRectTransform;

    [Header("UI Config")]
    [SerializeField] protected float shelfRowSpacing = 10f;
    [SerializeField] protected Vector2 addShelfButtonDefault;
    [SerializeField] protected Vector2 shelfSpawnDefault;
    [SerializeField] protected Vector2 addShelfOffset;
    [SerializeField] protected Vector2 shelfOffset;

    [Header("Dirty UI Fix")]
    [SerializeField] protected float dirtyLimY = -450f;
    [SerializeField] protected float dirtyOffsetY = 100f;
    private float addedSpawnPositionY = 0f;
    [SerializeField] protected WarehouseLayoutData currentWarehouseData = new WarehouseLayoutData();
    protected Dictionary<int, ShelfRowUI> activeShelfUIElements = new Dictionary<int, ShelfRowUI>();

    protected virtual void Awake()
    {
        ResolveContentRectTransform();
    }

    protected void ResolveContentRectTransform()
    {
        if (warehouseScrollViewContent != null)
        {
            contentRectTransform = warehouseScrollViewContent.GetComponent<RectTransform>();
        }
    }

    protected virtual Vector2 RebuildWarehouseUI(bool isEdit)
    {
        ResolveContentRectTransform();

        foreach (var kvp in activeShelfUIElements)
        {
            if (kvp.Value != null)
            {
                Destroy(kvp.Value.gameObject);
            }
        }
        activeShelfUIElements.Clear();

        List<CustomShelfData> shelves = currentWarehouseData?.customShelves;
        if (shelves == null || shelves.Count == 0)
        {
            DynamicContainer(shelfSpawnDefault.y - addShelfOffset.y);
            return shelfSpawnDefault + new Vector2(0f, addedSpawnPositionY) - addShelfOffset;
        }

        int lastIndex = shelves.Count - 1;
        Vector2 lastSpawnPos = shelfSpawnDefault;
        for (int i = 0; i < shelves.Count; i++)
        {
            CustomShelfData shelf = shelves[i];
            if (shelf == null) continue;

            lastSpawnPos.y -= shelf.rowCount * shelfRowSpacing;
            if (i < lastIndex)
            {
                lastSpawnPos.y -= shelfOffset.y;
            }
        }
        lastSpawnPos.y -= addShelfOffset.y;
        DynamicContainer(lastSpawnPos.y);

        if (shelfRowPrefab == null || warehouseScrollViewContent == null)
        {
            return lastSpawnPos;
        }

        lastSpawnPos = shelfSpawnDefault + new Vector2(0f, addedSpawnPositionY);
        for (int i = 0; i < shelves.Count; i++)
        {
            CustomShelfData shelf = shelves[i];
            if (shelf == null) continue;

            ShelfRowUI shelfUI = Instantiate(shelfRowPrefab, warehouseScrollViewContent);
            shelfUI.Initialize(shelf, isEdit);
            activeShelfUIElements[shelf.shelfId] = shelfUI;

            shelfUI.transform.localPosition = lastSpawnPos;
            lastSpawnPos.y -= shelf.rowCount * shelfRowSpacing;
            if (i < lastIndex)
            {
                lastSpawnPos.y -= shelfOffset.y;
            }
        }

        lastSpawnPos.y -= addShelfOffset.y;
        return lastSpawnPos;
    }

    private void DynamicContainer(float lastSpawnY)
    {
        ChangeRectTransformSize(0f);
        //Debug.Log($"DynamicContainer: lastSpawnY = {lastSpawnY}, dirtyLimY = {dirtyLimY}, dirtyOffsetY = {dirtyOffsetY}");

        if (lastSpawnY > dirtyLimY)
        {
            addedSpawnPositionY = 0f;
            return;
        }

        float offset = lastSpawnY - dirtyOffsetY;
        addedSpawnPositionY = -offset / 2f;
        ChangeRectTransformSize(offset);
    }

    private void ChangeRectTransformSize(float offset)
    {
        //Debug.Log($"ChangeRectTransformSize: offset = {offset}");
        ResolveContentRectTransform();
        if (contentRectTransform == null) return;

        Vector2 currentOffsetMin = contentRectTransform.offsetMin;
        currentOffsetMin.y = offset;
        contentRectTransform.offsetMin = currentOffsetMin;
    }
}