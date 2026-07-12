using UnityEngine;
using System.Collections.Generic;
using System.IO;

[RequireComponent(typeof(Camera))]
[RequireComponent(typeof(PanoramaProjectionEffect))]
public class PanoramaPaintGPU : MonoBehaviour
{
    [Header("Shader References")]
    public Shader brushShader;
    public Shader eraserShader;
    public Shader gridCompositeShader;
    public Shader sphereBrushShader; // Ensure this is set to "Hidden/PanoramaBrush"
    private Material sphereBrushMat;

    [Header("Interaction Settings")]
    public float rotateSpeed = 2.0f;
    public float zoomSpeed = 2.0f;
    public Color drawColor = Color.red;

    [Header("Cursor Settings")]
    [Tooltip("If left null, a triangle will be generated automatically.")]
    public Texture2D customPenCursor; 
    public Vector2 cursorHotspot = Vector2.zero;

    [Header("Perspective Ruler")]
    [Tooltip("Toggle with 'S'")]
    public bool enableSnapping = false;
    [Tooltip("Toggle with 'F'")]
    public bool useDiagonalSnapping = false;
    [Tooltip("Toggle with 'Shift + G'")]
    public bool useRotatedGrid = false;
    [Tooltip("Toggle with 'G'")]
    public bool showGrid = false;

    [Tooltip("Define your custom grid orientation here in the UI")]
    public Vector3 gridRotation = Vector3.zero;

    public enum GridAxisMode { 
        AllBox = 0, 
        InfiniteX_Walls = 1, 
        InfiniteY_Floor = 2, 
        InfiniteZ_Walls = 3, 
        AllInfinite = 4,
        HorizonOnly = 5,
        SphericalGlobe = 6
    }

    [Header("Grid Visualization")]
    [Range(1, 32)] public int gridSubdivisions = 8;
    public GridAxisMode activeGridAxis = GridAxisMode.AllBox;
    [Range(0.001f, 0.5f)] public float gridFalloff = 0.15f; 
    [Range(0.1f, 5.0f)] public float gridThickness = 1.0f;
    [Range(0.0f, 1.0f)] public float gridOpacity = 0.5f;

    public Color gridColorX = new Color(1, 0, 0, 1.0f);
    public Color gridColorY = new Color(0, 1, 0, 1.0f);
    public Color gridColorZ = new Color(0, 0, 1, 1.0f);

    private int lastGridSubdivisions;
    private GridAxisMode lastGridAxis;
    private float lastGridFalloff;
    private float lastGridThickness;
    private float lastGridOpacity;
    private Color lastGridColorX;
    private Color lastGridColorY;
    private Color lastGridColorZ;
    private Vector3 lastGridRotation;
    private bool lastShowGrid;
    private bool lastDiagonalMode;
    private bool lastUseRotatedGrid;
    private bool isSnappingActive = false;
    private Vector3 activeTargetVP = Vector3.zero;

    [Header("Snapping")]
    public float rulerLockThreshold = 0.005f;

    [Header("Brush Settings")]
    [Range(1, 200)] public float brushSize = 50.0f;
    [Range(1, 200)] public float eraserSize = 100.0f;
    [Range(0.01f, 0.5f)] public float brushSpacing = 0.05f;
    [Range(0.0f, 1.0f)] public float hardness = 0.8f;

    [Tooltip("Scales brush size with FOV to keep line width consistent on screen.")]
    public bool useSmartBrush = false; 
    private const float REFERENCE_FOV = 90.0f; 

    [HideInInspector] public bool isEraser = false;
    private bool wasEraser = false; 

    private Camera cam;
    private PanoramaProjectionEffect projectionEffect;
    private PanoramaLayerManager layerManager;

    [HideInInspector] public RenderTexture targetTexture;
    [HideInInspector] public bool allowCameraMovement = false;

    private Texture2D brushTexture;
    private Material brushMaterial;
    private Material eraserMaterial;
    private Material gridCompositeMat;

    private bool strokeInProgress = false;

    private Vector2? lastUvPos = null;
    private Vector3 lastMousePos;
    private const float sensitivityMultiplier = 0.1f;
    private const float TWO_PI = Mathf.PI * 2.0f;

    private float camPitch = 0f;
    private float camYaw = 0f;
    private float camRoll = 0f;

    private RenderTexture displayTexture;

    private Vector3 strokeStartP3D;
    private int lockedAxis = -1; 
    private Vector3 activeSnapNormal = Vector3.zero;

    private bool lineToolActive = false;
    private Vector2 lineStartUV;
    private Vector3 lineStartP3D;
    private RenderTexture linePreviewRT;

    // --- NEW: PERSPECTIVE CIRCLE TOOL STATE ---
    private enum CircleState { None, Radius, Arc }
    private CircleState circleState = CircleState.None;
    private bool altCirclePlane = false;
    private Vector3 circCenterP3D;
    private Vector3 circU3D;
    private Vector3 circV3D;
    private Vector3 circPlaneNormal;
    private float circPrevRawAngle;
    private float circAccumulatedAngle;

    void Start()
    {
        cam = GetComponent<Camera>();
        projectionEffect = GetComponent<PanoramaProjectionEffect>();
        layerManager = GetComponent<PanoramaLayerManager>();

        if (brushShader == null) brushShader = Shader.Find("Sprites/Default");
        if (eraserShader == null) eraserShader = Shader.Find("Hidden/PanoramaEraser");
        if (gridCompositeShader == null) gridCompositeShader = Shader.Find("Hidden/PanoramaGridComposite");
        if (sphereBrushShader == null) sphereBrushShader = Shader.Find("Hidden/PanoramaBrush");

        SyncCameraFromTransform();
        InitializeGPUResources();
        
        if (customPenCursor == null) customPenCursor = GenerateTriangleCursor();
        UpdateHardwareCursor(); 

        lastGridThickness = gridThickness;
        lastGridOpacity = gridOpacity;
        lastGridColorX = gridColorX;
        lastGridColorY = gridColorY;
        lastGridColorZ = gridColorZ;
        lastGridRotation = gridRotation;
        lastShowGrid = showGrid;
        lastDiagonalMode = useDiagonalSnapping;
        lastUseRotatedGrid = useRotatedGrid;
    }

    void OnDestroy()
    {
        if (displayTexture != null) { displayTexture.Release(); DestroyImmediate(displayTexture); }
        if (linePreviewRT != null) { linePreviewRT.Release(); DestroyImmediate(linePreviewRT); }
        if (brushTexture != null) DestroyImmediate(brushTexture);
        
        Cursor.SetCursor(null, Vector2.zero, CursorMode.Auto);
    }

    void InitializeGPUResources()
    {
        if (sphereBrushMat != null) DestroyImmediate(sphereBrushMat);
        if (brushMaterial != null) DestroyImmediate(brushMaterial);
        if (eraserMaterial != null) DestroyImmediate(eraserMaterial);
        if (gridCompositeMat != null) DestroyImmediate(gridCompositeMat);

        if (sphereBrushShader != null) sphereBrushMat = new Material(sphereBrushShader);
        
        GenerateBrushTexture(); 

        if (brushShader != null)
        {
            brushMaterial = new Material(brushShader);
            brushMaterial.mainTexture = brushTexture;
        }
        if (eraserShader != null)
        {
            eraserMaterial = new Material(eraserShader);
            eraserMaterial.mainTexture = brushTexture;
        }
        if (gridCompositeShader != null)
        {
            gridCompositeMat = new Material(gridCompositeShader);
        }

        if (projectionEffect.panoramaTexture != null)
        {
            if (displayTexture != null)
            {
                displayTexture.Release();
                DestroyImmediate(displayTexture);
            }
            Texture source = projectionEffect.panoramaTexture;
            displayTexture = new RenderTexture(source.width, source.height, 0, RenderTextureFormat.ARGB32);
            displayTexture.Create();
        }
    }

    void Update()
    {
        bool isCtrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
        bool isShift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
        bool isAlt = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
        bool isCircleTool = Input.GetKey(KeyCode.C); // The Circle Tool hotkey

        if (Input.GetKeyDown(KeyCode.F5)) { SavePanorama(); return; }
        if (Input.GetKeyDown(KeyCode.F6)) { LoadPanorama(); return; }

        HandleToolInput();

        isSnappingActive = false;
        
        if (isEraser != wasEraser)
        {
            UpdateHardwareCursor();
            wasEraser = isEraser;
        }

        if (HasGridSettingsChanged())
        {
            if (layerManager != null) layerManager.compositionDirty = true;
        }

        if (targetTexture == null && !allowCameraMovement)
        {
            projectionEffect.HideCursor();
            Cursor.SetCursor(null, Vector2.zero, CursorMode.Auto); 
            return;
        }

        Vector2 screenPos = Input.mousePosition;
        Vector2 screenUV = new Vector2(screenPos.x / Screen.width, screenPos.y / Screen.height);
        Vector3 currentP3D = ScreenPointToSphereVector(screenUV);

        bool isSpace = Input.GetKey(KeyCode.Space);
        bool isClick = Input.GetMouseButton(0);
        bool isPainting = isClick && !isSpace && !isCtrl && !isCircleTool;

        bool shouldSnap = enableSnapping || isShift;

        // Snapping logic for normal painting
        if (shouldSnap && isPainting && !isAlt)
        {
            if (Input.GetMouseButtonDown(0))
            {
                strokeStartP3D = currentP3D;
                lockedAxis = -1;
            }
            currentP3D = ApplyPerspectiveRuler(currentP3D);
            if (lockedAxis != -1)
            {
                isSnappingActive = true;
                if (layerManager != null) layerManager.compositionDirty = true;
            }
        }
        else
        {
            if (lockedAxis != -1)
            {
                lockedAxis = -1;
                activeTargetVP = Vector3.zero; 
                if (layerManager != null) layerManager.compositionDirty = true;
            }
        }

        Vector2 currentCursorUV = SphereVectorToUV(currentP3D);
        
        if (GUIUtility.hotControl == 0 && targetTexture != null)
        {
            float currentSize = isEraser ? eraserSize : brushSize;
            Color cursorCol = isEraser ? Color.black : new Color(drawColor.r, drawColor.g, drawColor.b, 1.0f);
            float effectiveSize = GetEffectiveBrushSize(currentSize);
            float radiusUV = (effectiveSize / targetTexture.height) * 0.5f;
            projectionEffect.UpdateCursor(currentCursorUV, radiusUV, cursorCol);
            
            if (!isEraser && Cursor.visible) UpdateHardwareCursor(); 
        }
        else
        {
            projectionEffect.HideCursor();
            Cursor.SetCursor(null, Vector2.zero, CursorMode.Auto);
        }

        if (GUIUtility.hotControl != 0) return;

        if (Input.GetMouseButtonDown(0)) lastMousePos = Input.mousePosition;

        bool isNavigation = (isSpace && isClick) || (isClick && targetTexture == null && allowCameraMovement);

        if (isNavigation)
        {
            Vector3 currentPos = Input.mousePosition;
            Vector3 delta = currentPos - lastMousePos;
            float t = projectionEffect.perspective / 100.0f;
            float damping = Mathf.Lerp(0.1f, 1.0f, t);
            float dx = delta.x * sensitivityMultiplier;
            float dy = delta.y * sensitivityMultiplier;

            if (isCtrl)
            {
                float proportionalStep = projectionEffect.perspective * 0.05f;
                float zoomChange = dx * zoomSpeed * proportionalStep;
                projectionEffect.perspective = Mathf.Clamp(projectionEffect.perspective - zoomChange, 1f, 100f);
            }
            else if (isShift)
            {
                camRoll -= dx * rotateSpeed * damping;
                ApplyRotation();
            }
            else
            {
                camYaw -= dx * rotateSpeed * damping;
                camPitch -= dy * rotateSpeed * damping;
                ApplyRotation();
            }
            lastUvPos = null;
        }
        // ====================================================================
        //  THE CIRCLE TOOL MACHINE (Hold C)
        // ====================================================================
        else if (isCircleTool && targetTexture != null)
        {
            if (Input.GetMouseButtonDown(0))
            {
                if (circleState == CircleState.None)
                {
                    if (layerManager != null) layerManager.SaveActiveLayerState();
                    
                    circleState = CircleState.Radius;
                    circCenterP3D = currentP3D;
                    strokeStartP3D = currentP3D; 
                    lockedAxis = -1;

                    if (linePreviewRT == null || linePreviewRT.width != targetTexture.width || linePreviewRT.height != targetTexture.height)
                    {
                        if (linePreviewRT != null) { linePreviewRT.Release(); DestroyImmediate(linePreviewRT); }
                        linePreviewRT = new RenderTexture(targetTexture.width, targetTexture.height, 0, RenderTextureFormat.ARGB32);
                        linePreviewRT.Create();
                    }
                    Graphics.Blit(targetTexture, linePreviewRT);
                }
                else if (circleState == CircleState.Arc)
                {
                    // Commit the drawn arc permanently to the layer
                    circleState = CircleState.None;
                    if (layerManager != null) layerManager.compositionDirty = true;
                }
            }
            
            if (circleState == CircleState.Radius)
            {
                if (Input.GetMouseButton(0))
                {
                    Vector3 endP3D = currentP3D;
                    
                    // Force snapping during radius drag to auto-align the plane
                    strokeStartP3D = circCenterP3D;
                    endP3D = ApplyPerspectiveRuler(currentP3D);
                    if (lockedAxis != -1) isSnappingActive = true;
                    
                    Graphics.Blit(linePreviewRT, targetTexture);
                    DrawLineStraightInternal(circCenterP3D, endP3D, targetTexture);
                    if (layerManager != null) layerManager.compositionDirty = true;
                }
                else if (Input.GetMouseButtonUp(0)) // Lock the Radius
                {
                    Vector3 endP3D = currentP3D;
                    strokeStartP3D = circCenterP3D;
                    endP3D = ApplyPerspectiveRuler(currentP3D);
                    
                    Vector3 Dc = circCenterP3D;
                    Vector3 De = endP3D;

                    Vector3 U_dir = activeTargetVP;
                    if (U_dir == Vector3.zero) U_dir = (De - Dc).normalized;

                    Vector3 gridY = Quaternion.Euler(gridRotation) * Vector3.up;
                    Vector3 gridX = Quaternion.Euler(gridRotation) * Vector3.right;
                    
                    Vector3 upVec = (Mathf.Abs(Vector3.Dot(U_dir, gridY)) < 0.9f) ? gridY : gridX;
                    Vector3 N1 = Vector3.Cross(U_dir, upVec).normalized;
                    Vector3 N2 = Vector3.Cross(U_dir, N1).normalized;

                    // --- THE FIX: Remove the auto-guessing math and just use the toggle ---
                    circPlaneNormal = altCirclePlane ? N1 : N2;

                    float DcN = Vector3.Dot(Dc, circPlaneNormal);
                    float DeN = Vector3.Dot(De, circPlaneNormal);

                    // Ensure the radius isn't zero and plane is valid
                    if (Mathf.Abs(DeN) > 0.001f && Vector3.Distance(Dc, De) > 0.001f) {
                        Vector3 Pe = De * (DcN / DeN);
                        circU3D = Pe - Dc;
                        circV3D = Vector3.Cross(circPlaneNormal, circU3D.normalized).normalized * circU3D.magnitude;
                        
                        circleState = CircleState.Arc;
                        circAccumulatedAngle = 0f;
                        circPrevRawAngle = 0f;
                    } else {
                        Graphics.Blit(linePreviewRT, targetTexture); // Revert
                        circleState = CircleState.None;
                    }
                    if (layerManager != null) layerManager.compositionDirty = true;
                }
            }
            else if (circleState == CircleState.Arc)
            {
                // --- THE FIX: Press X to flip the active plane instantly ---
                if (Input.GetKeyDown(KeyCode.X))
                {
                    altCirclePlane = !altCirclePlane;
                    
                    // Re-calculate the normals based on the new toggle
                    Vector3 U_dir = circU3D.normalized;
                    Vector3 gridY = Quaternion.Euler(gridRotation) * Vector3.up;
                    Vector3 gridX = Quaternion.Euler(gridRotation) * Vector3.right;
                    Vector3 upVec = (Mathf.Abs(Vector3.Dot(U_dir, gridY)) < 0.9f) ? gridY : gridX;
                    Vector3 N1 = Vector3.Cross(U_dir, upVec).normalized;
                    Vector3 N2 = Vector3.Cross(U_dir, N1).normalized;

                    circPlaneNormal = altCirclePlane ? N1 : N2;
                    
                    // Update the V vector to match the flipped plane
                    circV3D = Vector3.Cross(circPlaneNormal, U_dir).normalized * circU3D.magnitude;
                }
                // Hovering, sweep the arc out mathematically
                Vector3 D = currentP3D;
                float DN = Vector3.Dot(D, circPlaneNormal);
                float DcN = Vector3.Dot(circCenterP3D, circPlaneNormal);

                if (Mathf.Abs(DN) > 0.001f) {
                    Vector3 P = D * (DcN / DN);
                    Vector3 W = P - circCenterP3D;
                    
                    float cosTheta = Vector3.Dot(W, circU3D) / circU3D.sqrMagnitude;
                    float sinTheta = Vector3.Dot(W, circV3D) / circV3D.sqrMagnitude;
                    float rawAngle = Mathf.Atan2(sinTheta, cosTheta);
                    
                    if (circAccumulatedAngle == 0f && circPrevRawAngle == 0f) {
                        circPrevRawAngle = rawAngle;
                    }

                    // Track multi-rotations cleanly
                    float delta = rawAngle - circPrevRawAngle;
                    if (delta > Mathf.PI) delta -= TWO_PI;
                    if (delta < -Mathf.PI) delta += TWO_PI;
                    
                    circAccumulatedAngle += delta;
                    circPrevRawAngle = rawAngle;

                    if (circAccumulatedAngle > TWO_PI) circAccumulatedAngle = TWO_PI;
                    if (circAccumulatedAngle < -TWO_PI) circAccumulatedAngle = -TWO_PI;
                    
                    float displayAngle = circAccumulatedAngle;

                    // If they drag all the way around, or hold Shift, snap to a Full Circle
                    if (Mathf.Abs(Mathf.Abs(displayAngle) - TWO_PI) < 0.15f || isShift) 
                        displayAngle = TWO_PI * Mathf.Sign(displayAngle == 0 ? 1 : displayAngle);
                    
                    Graphics.Blit(linePreviewRT, targetTexture);
                    DrawArc3D(circCenterP3D, circU3D, circV3D, displayAngle, targetTexture);
                    if (layerManager != null) layerManager.compositionDirty = true;
                }
            }
        }
        else if (isPainting && targetTexture != null)
        {
            if (!strokeInProgress)
            {
                if (layerManager != null) layerManager.SaveActiveLayerState();
                strokeInProgress = true;
            }

            if (isAlt)
            {
                if (Input.GetMouseButtonDown(0))
                {
                    lineToolActive = true;
                    
                    lockedAxis = -1; 
                    strokeStartP3D = currentP3D;
                    
                    if (enableSnapping || isShift)
                    {
                        lineStartP3D = ApplyPerspectiveRuler(currentP3D);
                        if (lockedAxis != -1) isSnappingActive = true; 
                    }
                    else
                    {
                        lineStartP3D = currentP3D;
                    }
                    
                    lineStartUV = SphereVectorToUV(lineStartP3D);
                    
                    if (linePreviewRT == null || linePreviewRT.width != targetTexture.width || linePreviewRT.height != targetTexture.height)
                    {
                        if (linePreviewRT != null) { linePreviewRT.Release(); DestroyImmediate(linePreviewRT); }
                        linePreviewRT = new RenderTexture(targetTexture.width, targetTexture.height, 0, RenderTextureFormat.ARGB32);
                        linePreviewRT.Create();
                    }
                    Graphics.Blit(targetTexture, linePreviewRT);
                }
                
                if (lineToolActive)
                {
                    Graphics.Blit(linePreviewRT, targetTexture);
                    
                    Vector3 endP3D = currentP3D;
                    
                    if (enableSnapping || isShift)
                    {
                        strokeStartP3D = lineStartP3D; 
                        endP3D = ApplyPerspectiveRuler(currentP3D);
                        if (lockedAxis != -1) isSnappingActive = true;
                    }

                    DrawLineStraightInternal(lineStartP3D, endP3D, targetTexture);
                    if (layerManager != null) layerManager.compositionDirty = true;
                }
            }
            else
            {
                if (lastUvPos == null) lastUvPos = currentCursorUV;
                PaintStroke(lastUvPos.Value, currentCursorUV);
                lastUvPos = currentCursorUV;
            }
        }
        else
        {
            lineToolActive = false;
            lastUvPos = null;
            strokeInProgress = false;
        }

        // --- CATCH CANCEL: Restore canvas if the user lets go of C ---
        if (!isCircleTool && circleState != CircleState.None)
        {
            if (linePreviewRT != null && targetTexture != null) Graphics.Blit(linePreviewRT, targetTexture);
            circleState = CircleState.None;
            if (layerManager != null) layerManager.compositionDirty = true;
        }

        if (isClick) lastMousePos = Input.mousePosition;
    }

    void UpdateHardwareCursor()
    {
        if (isEraser)
        {
            Cursor.SetCursor(null, Vector2.zero, CursorMode.Auto);
        }
        else
        {
            Cursor.SetCursor(customPenCursor, cursorHotspot, CursorMode.Auto);
        }
    }

    Texture2D GenerateTriangleCursor()
    {
        int size = 32;
        Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
        tex.filterMode = FilterMode.Point; 
        Color[] colors = new Color[size * size];

        for (int i = 0; i < colors.Length; i++) colors[i] = Color.clear;
        
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int drawY = size - 1 - y;
                bool inside = false;
                
                float u = x;
                float v = drawY;

                if (u >= 0 && v >= 0)
                {
                    if (u < 18 && v < 18)
                    {
                        if (v >= u * 0.7f)
                        {
                            if (u >= v * 0.7f)
                            {
                                if (u + v < 25) 
                                {
                                     inside = true;
                                }
                            }
                        }
                    }
                }

                if (inside) colors[y * size + x] = Color.black;
            }
        }
        
        Color[] borderedColors = (Color[])colors.Clone();
        for (int y = 1; y < size - 1; y++)
        {
            for (int x = 1; x < size - 1; x++)
            {
                int idx = y * size + x;
                if (colors[idx].a > 0.9f) 
                {
                    SetBorderPixel(x+1, y, size, borderedColors);
                    SetBorderPixel(x-1, y, size, borderedColors);
                    SetBorderPixel(x, y+1, size, borderedColors);
                    SetBorderPixel(x, y-1, size, borderedColors);
                }
            }
        }

        for(int i=0; i<colors.Length; i++) {
            if (colors[i].a > 0) borderedColors[i] = colors[i];
        }

        tex.SetPixels(borderedColors);
        tex.Apply();
        return tex;
    }

    void SetBorderPixel(int x, int y, int size, Color[] cols)
    {
        int idx = y * size + x;
        if (cols[idx].a == 0) cols[idx] = Color.white;
    }

    void HandleToolInput()
    {
        bool isCtrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
        bool isShift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);

        if (Input.GetKeyDown(KeyCode.B) || Input.GetKeyDown(KeyCode.P) || Input.GetKeyDown(KeyCode.Q)) isEraser = false;
        if (Input.GetKeyDown(KeyCode.E)) isEraser = true;

        if (Input.GetKeyDown(KeyCode.G))
        {
            if (isShift) useRotatedGrid = !useRotatedGrid;
            else showGrid = !showGrid;
            if (layerManager != null) layerManager.compositionDirty = true;
        }

        if (Input.GetKeyDown(KeyCode.S) && !isCtrl)
        {
            enableSnapping = !enableSnapping;
        }

        if (Input.GetKeyDown(KeyCode.F))
        {
            useDiagonalSnapping = !useDiagonalSnapping;
            if (layerManager != null) layerManager.compositionDirty = true; 
        }

        if (Input.GetKeyDown(KeyCode.Z) && isCtrl)
        {
            if (layerManager != null)
            {
                if (isShift) layerManager.RedoActiveLayer();
                else layerManager.UndoActiveLayer();
            }
        }
    }

    bool HasGridSettingsChanged()
    {
        bool changed = false;

        if (useRotatedGrid != lastUseRotatedGrid) { lastUseRotatedGrid = useRotatedGrid; changed = true; }
        if (gridThickness != lastGridThickness) { lastGridThickness = gridThickness; changed = true; }
        if (gridOpacity != lastGridOpacity) { lastGridOpacity = gridOpacity; changed = true; }
        if (gridColorX != lastGridColorX) { lastGridColorX = gridColorX; changed = true; }
        if (gridColorY != lastGridColorY) { lastGridColorY = gridColorY; changed = true; }
        if (gridColorZ != lastGridColorZ) { lastGridColorZ = gridColorZ; changed = true; }
        if (gridRotation != lastGridRotation) { lastGridRotation = gridRotation; changed = true; }
        if (showGrid != lastShowGrid) { lastShowGrid = showGrid; changed = true; }
        if (useDiagonalSnapping != lastDiagonalMode) { lastDiagonalMode = useDiagonalSnapping; changed = true; }
        if (gridSubdivisions != lastGridSubdivisions) { lastGridSubdivisions = gridSubdivisions; changed = true; }
        if (activeGridAxis != lastGridAxis) { lastGridAxis = activeGridAxis; changed = true; }
        if (gridFalloff != lastGridFalloff) { lastGridFalloff = gridFalloff; changed = true; }
        return changed;
    }

    public void UpdateGridDisplay(RenderTexture sourceComposite)
    {
        if (gridCompositeMat == null || sourceComposite == null) return;

        if (displayTexture == null || displayTexture.width != sourceComposite.width || displayTexture.height != sourceComposite.height)
        {
            if (displayTexture != null) { displayTexture.Release(); DestroyImmediate(displayTexture); }
            displayTexture = new RenderTexture(sourceComposite.width, sourceComposite.height, 0, RenderTextureFormat.ARGB32);
            displayTexture.Create();
        }

        Vector3 currentGridRot = useRotatedGrid ? gridRotation : Vector3.zero;

        gridCompositeMat.SetFloat("_UseGrid", showGrid ? 1.0f : 0.0f);
        gridCompositeMat.SetFloat("_ShowDiagonals", (useDiagonalSnapping || showGrid) ? 1.0f : 0.0f);

        float axisToSend = isSnappingActive ? (float)lockedAxis : -1.0f;
        gridCompositeMat.SetFloat("_ActiveAxis", axisToSend);

        if (isSnappingActive) {
            gridCompositeMat.SetVector("_GhostNormal", new Vector4(activeSnapNormal.x, activeSnapNormal.y, activeSnapNormal.z, 1.0f));
            gridCompositeMat.SetVector("_TargetVP", new Vector4(activeTargetVP.x, activeTargetVP.y, activeTargetVP.z, 1.0f));

            Color ghostColor = Color.white;
            if (lockedAxis == 0) ghostColor = gridColorX;      
            else if (lockedAxis == 1) ghostColor = gridColorY; 
            else if (lockedAxis == 2) ghostColor = gridColorZ; 
            else if (lockedAxis >= 10 && lockedAxis <= 11) ghostColor = Color.yellow;  
            else if (lockedAxis >= 12 && lockedAxis <= 13) ghostColor = Color.magenta; 
            else if (lockedAxis >= 14 && lockedAxis <= 15) ghostColor = Color.cyan;    
            
            gridCompositeMat.SetColor("_GhostColor", ghostColor);
        } else {
            gridCompositeMat.SetVector("_GhostNormal", Vector4.zero);
            gridCompositeMat.SetVector("_TargetVP", Vector4.zero);
            gridCompositeMat.SetColor("_GhostColor", Color.clear);
        }

        if (showGrid || enableSnapping) {
            gridCompositeMat.SetColor("_ColorX", gridColorX);
            gridCompositeMat.SetColor("_ColorY", gridColorY);
            gridCompositeMat.SetColor("_ColorZ", gridColorZ);
            
            gridCompositeMat.SetFloat("_Subdivisions", (float)gridSubdivisions);
            gridCompositeMat.SetFloat("_GridAxisMode", (float)activeGridAxis);
            gridCompositeMat.SetFloat("_Falloff", gridFalloff); 
            
            gridCompositeMat.SetFloat("_Thickness", gridThickness);
            gridCompositeMat.SetFloat("_Opacity", gridOpacity);

            Matrix4x4 m = Matrix4x4.Rotate(Quaternion.Euler(currentGridRot));
            gridCompositeMat.SetVector("_Rot0", m.GetRow(0));
            gridCompositeMat.SetVector("_Rot1", m.GetRow(1));
            gridCompositeMat.SetVector("_Rot2", m.GetRow(2));
        }

        Graphics.Blit(sourceComposite, displayTexture, gridCompositeMat);
        projectionEffect.overlayTexture = displayTexture;
    }

    Vector3 ApplyPerspectiveRuler(Vector3 currentP)
    {
        Vector3 currentGridRot = useRotatedGrid ? gridRotation : Vector3.zero;
        Quaternion gridRot = Quaternion.Euler(currentGridRot);
        
        Vector3[] primaryVPs = new Vector3[] { gridRot * Vector3.right, gridRot * Vector3.up, gridRot * Vector3.forward };

        Vector3[] diagonalVPs = new Vector3[] {
            gridRot * new Vector3(1, 1, 0).normalized, gridRot * new Vector3(-1, 1, 0).normalized,
            gridRot * new Vector3(1, 0, 1).normalized, gridRot * new Vector3(-1, 0, 1).normalized,
            gridRot * new Vector3(0, 1, 1).normalized, gridRot * new Vector3(0, -1, 1).normalized
        };

        Vector3[] targetAxes = useDiagonalSnapping ? diagonalVPs : primaryVPs;
        int startIndex = useDiagonalSnapping ? 10 : 0;

        if (lockedAxis == -1)
        {
            float dist = Vector3.Distance(currentP, strokeStartP3D);
            if (dist > rulerLockThreshold)
            {
                Vector3 strokeDir = (currentP - strokeStartP3D).normalized;
                
                float bestDot = -1.0f;
                int bestIndex = -1;

                for(int i=0; i<targetAxes.Length; i++)
                {
                    Vector3 vp = targetAxes[i];
                    Vector3 planeNormal = Vector3.Cross(strokeStartP3D, vp).normalized;
                    Vector3 tangent = Vector3.Cross(planeNormal, strokeStartP3D).normalized;
                    
                    float dot = Mathf.Abs(Vector3.Dot(strokeDir, tangent));
                    if(dot > bestDot)
                    {
                        bestDot = dot;
                        bestIndex = i;
                    }
                }
                
                lockedAxis = startIndex + bestIndex;
            }
            else return currentP;
        }

        int index = lockedAxis - startIndex;
        if(index < 0 || index >= targetAxes.Length) index = 0;

        Vector3 targetVP = targetAxes[index];
        Vector3 finalNormal = Vector3.Cross(strokeStartP3D, targetVP).normalized;
        activeSnapNormal = finalNormal;
        activeTargetVP = targetVP; 
        return Vector3.ProjectOnPlane(currentP, finalNormal).normalized;
    }

    Vector3 ScreenPointToSphereVector(Vector2 screenUV)
    {
        Vector2 coord = (screenUV - new Vector2(0.5f, 0.5f)) * 2.0f;
        coord.x *= cam.aspect;
        float r = coord.magnitude;
        Vector3 rayDir = new Vector3(0, 0, 1);
        if (r > 0.0001f)
        {
            float fisheyeAmt = projectionEffect.fisheyePerspective / 100.0f;
            float t = (projectionEffect.perspective - 1.0f) / 99.0f;
            float minScale = Mathf.Tan(projectionEffect.minFov * 0.5f * Mathf.Deg2Rad);
            float maxScale = Mathf.Tan(projectionEffect.maxFov * 0.5f * Mathf.Deg2Rad);
            float perspScale = Mathf.Lerp(minScale, maxScale, t);
            float scaledR = r * perspScale;
            float theta = Mathf.Lerp(Mathf.Atan(scaledR), 2.0f * Mathf.Atan(scaledR), fisheyeAmt * fisheyeAmt * (3.0f - 2.0f * fisheyeAmt));
            float sinTheta = Mathf.Sin(theta);
            float cosTheta = Mathf.Cos(theta);
            Vector2 dir2D = coord / r;
            rayDir.x = dir2D.x * sinTheta;
            rayDir.y = -dir2D.y * sinTheta;
            rayDir.z = cosTheta;
        }
        return (cam.transform.rotation * rayDir).normalized;
    }

    Vector2 SphereVectorToUV(Vector3 p)
    {
        float lon = Mathf.Atan2(p.x, p.z);
        float lat = Mathf.Asin(Mathf.Clamp(p.y, -1.0f, 1.0f));
        Vector2 uv;
        uv.x = Mathf.Repeat(lon / TWO_PI + 0.5f, 1.0f);
        uv.y = Mathf.Clamp01(0.5f - lat / Mathf.PI);
        return uv;
    }

    public void SyncCameraFromTransform()
    {
        Vector3 rot = cam.transform.eulerAngles;
        camPitch = rot.x;
        camYaw = rot.y;
        camRoll = rot.z;
        if (camPitch > 180) camPitch -= 360;
    }

    void ApplyRotation()
    {
        transform.rotation = Quaternion.Euler(camPitch, camYaw, camRoll);
    }

    public void SavePanorama()
    {
        Texture source = projectionEffect.panoramaTexture;
        if (source == null || targetTexture == null) return;
        string timestamp = System.DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string defaultName = $"Panorama_{timestamp}.jpg";
        string path = SimpleFileBrowser.SaveFile("Save Panorama", defaultName, "jpg");

        if (string.IsNullOrEmpty(path)) return;

        RenderTexture bakedRT = RenderTexture.GetTemporary(source.width, source.height, 0, RenderTextureFormat.ARGB32);
        Graphics.Blit(source, bakedRT);
        Material compositor = new Material(Shader.Find("Sprites/Default"));

        Graphics.Blit(targetTexture, bakedRT, compositor);

        Texture2D resultTex = new Texture2D(source.width, source.height, TextureFormat.RGB24, false);
        RenderTexture.active = bakedRT;
        resultTex.ReadPixels(new Rect(0, 0, source.width, source.height), 0, 0);
        resultTex.Apply();
        RenderTexture.active = null;

        byte[] bytes = resultTex.EncodeToJPG(90);
        if (!path.ToLower().EndsWith(".jpg") && !path.ToLower().EndsWith(".jpeg")) path += ".jpg";
        File.WriteAllBytes(path, bytes);

        RenderTexture.ReleaseTemporary(bakedRT);
        Destroy(resultTex);
        Destroy(compositor);
#if UNITY_EDITOR
        UnityEditor.AssetDatabase.Refresh();
#endif
    }

    public void LoadPanorama()
    {
        string path = SimpleFileBrowser.OpenFile("Load Panorama");
        if (string.IsNullOrEmpty(path)) return;

        if (File.Exists(path))
        {
            byte[] bytes = File.ReadAllBytes(path);
            Texture2D newPano = new Texture2D(2, 2);
            if (newPano.LoadImage(bytes))
            {
                projectionEffect.panoramaTexture = newPano;
                InitializeGPUResources();
            }
        }
    }
    
    void PaintStroke(Vector2 startUV, Vector2 endUV)
    {
        if (targetTexture == null) return;
        
        Material currentMat = isEraser ? eraserMaterial : sphereBrushMat;
        if (currentMat == null) return;

        RenderTexture.active = targetTexture;
        GL.PushMatrix();
        GL.LoadOrtho();

        float currentSize = isEraser ? eraserSize : brushSize;
        float effectiveSize = GetEffectiveBrushSize(currentSize);
        float radiusUV = (effectiveSize / targetTexture.height) * 0.5f; 
        float radiusRad = radiusUV * Mathf.PI;

        currentMat.SetColor("_Color", drawColor);
        currentMat.SetFloat("_Hardness", hardness);
        currentMat.SetFloat("_BrushRadius", radiusRad);

        float dx = endUV.x - startUV.x;
        if (dx > 0.5f) endUV.x -= 1.0f;
        else if (dx < -0.5f) endUV.x += 1.0f;

        float distance = Vector2.Distance(startUV, endUV);
        float stepSize = Mathf.Max(0.0001f, (radiusUV * 2.0f) * brushSpacing);
        
        int steps = Mathf.CeilToInt(distance / stepSize);
        if (steps <= 0) steps = 1;

        for (int i = 0; i <= steps; i++)
        {
            float t = (float)i / steps;
            Vector2 pos = Vector2.Lerp(startUV, endUV, t);
            pos.x = Mathf.Repeat(pos.x, 1.0f);

            currentMat.SetVector("_BrushCenter", new Vector4(pos.x, pos.y, 0, 0));
            currentMat.SetPass(0); 

            float lat = (pos.y - 0.5f) * Mathf.PI; 
            float yMin = pos.y - radiusUV;
            float yMax = pos.y + radiusUV;

            if (Mathf.Abs(lat) > 1.2f) {
                GL.Begin(GL.QUADS);
                GL.TexCoord2(0, yMin); GL.Vertex3(0, yMin, 0);
                GL.TexCoord2(0, yMax); GL.Vertex3(0, yMax, 0);
                GL.TexCoord2(1, yMax); GL.Vertex3(1, yMax, 0);
                GL.TexCoord2(1, yMin); GL.Vertex3(1, yMin, 0);
                GL.End();
            } else {
                float stretch = 1.0f / Mathf.Cos(lat);
                float xRadius = radiusUV * stretch * 0.5f; 
                float xMin = pos.x - xRadius;
                float xMax = pos.x + xRadius;

                GL.Begin(GL.QUADS);
                GL.TexCoord2(xMin, yMin); GL.Vertex3(xMin, yMin, 0);
                GL.TexCoord2(xMin, yMax); GL.Vertex3(xMin, yMax, 0);
                GL.TexCoord2(xMax, yMax); GL.Vertex3(xMax, yMax, 0);
                GL.TexCoord2(xMax, yMin); GL.Vertex3(xMax, yMin, 0);
                GL.End();
                
                if (xMin < 0) {
                    GL.Begin(GL.QUADS);
                    GL.TexCoord2(xMin+1, yMin); GL.Vertex3(xMin+1, yMin, 0);
                    GL.TexCoord2(xMin+1, yMax); GL.Vertex3(xMin+1, yMax, 0);
                    GL.TexCoord2(xMax+1, yMax); GL.Vertex3(xMax+1, yMax, 0);
                    GL.TexCoord2(xMax+1, yMin); GL.Vertex3(xMax+1, yMin, 0);
                    GL.End();
                } else if (xMax > 1) {
                    GL.Begin(GL.QUADS);
                    GL.TexCoord2(xMin-1, yMin); GL.Vertex3(xMin-1, yMin, 0);
                    GL.TexCoord2(xMin-1, yMax); GL.Vertex3(xMin-1, yMax, 0);
                    GL.TexCoord2(xMax-1, yMax); GL.Vertex3(xMax-1, yMax, 0);
                    GL.TexCoord2(xMax-1, yMin); GL.Vertex3(xMax-1, yMin, 0);
                    GL.End();
                }
            }
        }

        GL.PopMatrix();
        RenderTexture.active = null;
    }

    // --- NEW: Arc Extrusion Renderer ---
    void DrawArc3D(Vector3 Dc, Vector3 U, Vector3 V, float angle, RenderTexture rt)
    {
        if (rt == null || Mathf.Abs(angle) < 0.001f) return;
        
        // Dynamically adjust fidelity based on how much arc we are sweeping
        int steps = Mathf.Max(16, Mathf.CeilToInt(Mathf.Abs(angle) * 48f / Mathf.PI));
        Vector3 prevP3D = (Dc + U).normalized;

        for (int i = 1; i <= steps; i++)
        {
            float t = (float)i / steps;
            float currentAngle = angle * t;
            Vector3 P = Dc + U * Mathf.Cos(currentAngle) + V * Mathf.Sin(currentAngle);
            Vector3 nextP3D = P.normalized;
            DrawLineStraightInternal(prevP3D, nextP3D, rt);
            prevP3D = nextP3D;
        }
    }

    // --- REFACTORED: Unified Internal Line Render Function ---
    void DrawLineStraightInternal(Vector3 startP3D, Vector3 endP3D, RenderTexture rt)
    {
        if (rt == null) return;

        Material currentMat = isEraser ? eraserMaterial : sphereBrushMat;
        if (currentMat == null) return;

        RenderTexture.active = rt;
        GL.PushMatrix();
        GL.LoadOrtho();

        float currentSize = isEraser ? eraserSize : brushSize;
        float effectiveSize = GetEffectiveBrushSize(currentSize);
        float radiusUV = (effectiveSize / rt.height) * 0.5f;
        float radiusRad = radiusUV * Mathf.PI;
        
        float stepSize = Mathf.Max(0.0001f, (radiusUV * 2.0f) * brushSpacing);

        float arcLength = Mathf.Acos(Mathf.Clamp(Vector3.Dot(startP3D, endP3D), -1f, 1f));
        int steps = Mathf.CeilToInt(arcLength / stepSize);
        if (steps <= 0) steps = 1;

        currentMat.SetColor("_Color", drawColor);
        currentMat.SetFloat("_Hardness", hardness);
        currentMat.SetFloat("_BrushRadius", radiusRad);

        for (int i = 0; i <= steps; i++)
        {
            float t = (float)i / steps;
            Vector3 p3D = Vector3.Slerp(startP3D, endP3D, t).normalized;
            Vector2 uv = SphereVectorToUV(p3D);

            currentMat.SetVector("_BrushCenter", new Vector4(uv.x, uv.y, 0, 0));
            currentMat.SetPass(0);

            float lat = (uv.y - 0.5f) * Mathf.PI;
            float yMin = uv.y - radiusUV; float yMax = uv.y + radiusUV;

            if (Mathf.Abs(lat) > 1.2f) {
                GL.Begin(GL.QUADS);
                GL.TexCoord2(0, yMin); GL.Vertex3(0, yMin, 0);
                GL.TexCoord2(0, yMax); GL.Vertex3(0, yMax, 0);
                GL.TexCoord2(1, yMax); GL.Vertex3(1, yMax, 0);
                GL.TexCoord2(1, yMin); GL.Vertex3(1, yMin, 0);
                GL.End();
            } else {
                float stretch = 1.0f / Mathf.Cos(lat);
                float xRadius = radiusUV * stretch * 0.5f;
                float xMin = uv.x - xRadius; float xMax = uv.x + xRadius;
                
                GL.Begin(GL.QUADS);
                GL.TexCoord2(xMin, yMin); GL.Vertex3(xMin, yMin, 0);
                GL.TexCoord2(xMin, yMax); GL.Vertex3(xMin, yMax, 0);
                GL.TexCoord2(xMax, yMax); GL.Vertex3(xMax, yMax, 0);
                GL.TexCoord2(xMax, yMin); GL.Vertex3(xMax, yMin, 0);
                GL.End();

                if(xMin < 0) {
                    GL.Begin(GL.QUADS);
                    GL.TexCoord2(xMin+1,yMin); GL.Vertex3(xMin+1,yMin,0);
                    GL.TexCoord2(xMin+1,yMax); GL.Vertex3(xMin+1,yMax,0);
                    GL.TexCoord2(xMax+1,yMax); GL.Vertex3(xMax+1,yMax,0);
                    GL.TexCoord2(xMax+1,yMin); GL.Vertex3(xMax+1,yMin,0);
                    GL.End();
                } else if(xMax > 1) {
                    GL.Begin(GL.QUADS);
                    GL.TexCoord2(xMin-1,yMin); GL.Vertex3(xMin-1,yMin,0);
                    GL.TexCoord2(xMin-1,yMax); GL.Vertex3(xMin-1,yMax,0);
                    GL.TexCoord2(xMax-1,yMax); GL.Vertex3(xMax-1,yMax,0);
                    GL.TexCoord2(xMax-1,yMin); GL.Vertex3(xMax-1,yMin,0);
                    GL.End();
                }
            }
        }

        GL.PopMatrix();
        RenderTexture.active = null;
    }

    void GenerateBrushTexture()
    {
        if (brushTexture != null) DestroyImmediate(brushTexture);

        int res = 128;
        brushTexture = new Texture2D(res, res, TextureFormat.ARGB32, false);
        Color[] colors = new Color[res * res];
        Vector2 center = new Vector2(res * 0.5f, res * 0.5f);
        float maxRadius = res * 0.5f;
        for (int y = 0; y < res; y++)
        {
            for (int x = 0; x < res; x++)
            {
                float dist = Vector2.Distance(new Vector2(x, y), center);
                float alpha = 1.0f - Mathf.Clamp01((dist - (maxRadius * hardness)) / (maxRadius * (1f - hardness + 0.01f)));
                colors[y * res + x] = new Color(1, 1, 1, alpha);
            }
        }
        brushTexture.SetPixels(colors);
        brushTexture.Apply();
    }

    public float GetEffectiveBrushSize(float baseSize)
    {
        if (!useSmartBrush || projectionEffect == null) return baseSize;
        float currentFOV = projectionEffect.calculatedVerticalFOV; 
        return baseSize * (currentFOV / REFERENCE_FOV);
    }
}