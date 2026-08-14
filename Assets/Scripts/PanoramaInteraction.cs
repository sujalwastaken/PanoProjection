using UnityEngine;
using System.Collections;
using System.Collections.Generic;
using System.IO;

[RequireComponent(typeof(Camera))]
[RequireComponent(typeof(PanoramaProjectionEffect))]
public class PanoramaPaintGPU : MonoBehaviour
{
    // --- TOOL STATE MACHINE ---
    public enum ToolMode { Paint, Eraser, Transform }
    [Header("Core State")]
    public ToolMode currentTool = ToolMode.Paint;

    [Header("Shader References")]
    public Shader brushShader;
    public Shader eraserShader;
    public Shader gridCompositeShader;
    public Shader sphereBrushShader;
    public Shader decalShader;      
    public Shader transformShader;  
    
    private Material sphereBrushMat;
    private Material decalMat;
    private Material transformMat;

    [Header("Interaction Settings")]
    public float rotateSpeed = 2.0f;
    public float zoomSpeed = 2.0f;
    public Color drawColor = Color.red;

    [Header("Cursor Settings")]
    [Tooltip("If left null, a triangle will be generated automatically.")]
    public Texture2D customPenCursor; 
    public Vector2 cursorHotspot = Vector2.zero;

    [Header("Perspective Ruler")]
    public bool enableSnapping = false;
    public bool useDiagonalSnapping = false;
    public bool showGrid = false;
    public Vector3 gridRotation = Vector3.zero;

    public enum GridAxisMode { AllBox = 0, InfiniteX_Walls = 1, InfiniteY_Floor = 2, InfiniteZ_Walls = 3, AllInfinite = 4, HorizonOnly = 5, SphericalGlobe = 6 }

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
    private bool isSnappingActive = false;
    private Vector3 activeTargetVP = Vector3.zero;

    [Header("Snapping")]
    public float rulerLockThreshold = 0.005f;

    [Header("Brush Settings")]
    [Range(1, 200)] public float brushSize = 50.0f;
    [Range(1, 200)] public float eraserSize = 100.0f;
    [Range(0.01f, 0.5f)] public float brushSpacing = 0.05f;
    [Range(0.0f, 1.0f)] public float hardness = 0.8f;
    public bool useSmartBrush = false; 
    private const float REFERENCE_FOV = 90.0f; 

    [HideInInspector] public bool isEraser = false;
    private bool wasEraser = false; 

    // --- TRANSFORM & IMPORT STATE ---
    private Texture2D floatingImage;
    private RenderTexture floatingSphereLayer;
    private bool isTransformingFlatDecal = false; 
    private Vector3 transformRotation = Vector3.zero;
    private float transformScaleFOV = 90.0f; 
    private float transformLayerScale = 1.0f;
    private Vector3 lastMousePosTransform;

    // --- TRANSFORM UI HANDLES ---
    private enum TransformHandle { None, Move, ScaleTL, ScaleTR, ScaleBR, ScaleBL, Rotate }
    private TransformHandle activeHandle = TransformHandle.None;
    private Texture2D whiteTex; 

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

    void Start()
    {
        cam = GetComponent<Camera>();
        projectionEffect = GetComponent<PanoramaProjectionEffect>();
        layerManager = GetComponent<PanoramaLayerManager>();

        if (brushShader == null) brushShader = Shader.Find("Sprites/Default");
        if (eraserShader == null) eraserShader = Shader.Find("Hidden/PanoramaEraser");
        if (gridCompositeShader == null) gridCompositeShader = Shader.Find("Hidden/PanoramaGridComposite");
        if (sphereBrushShader == null) sphereBrushShader = Shader.Find("Hidden/PanoramaBrush");
        if (decalShader == null) decalShader = Shader.Find("Hidden/PanoramaDecal");
        if (transformShader == null) transformShader = Shader.Find("Hidden/PanoramaTransform");

        whiteTex = new Texture2D(1, 1);
        whiteTex.SetPixel(0, 0, Color.white);
        whiteTex.Apply();

        SyncCameraFromTransform();
        InitializeGPUResources();
        
        if (customPenCursor == null) customPenCursor = GenerateTriangleCursor();
        UpdateHardwareCursor(); 

        lastGridSubdivisions = gridSubdivisions;
        lastGridAxis = activeGridAxis;
        lastGridFalloff = gridFalloff;
        lastGridThickness = gridThickness;
        lastGridOpacity = gridOpacity;
        lastGridColorX = gridColorX;
        lastGridColorY = gridColorY;
        lastGridColorZ = gridColorZ;
        lastGridRotation = gridRotation;
        lastShowGrid = showGrid;
        lastDiagonalMode = useDiagonalSnapping;
    }

    void OnDestroy()
    {
        if (displayTexture != null) { displayTexture.Release(); DestroyImmediate(displayTexture); }
        if (linePreviewRT != null) { linePreviewRT.Release(); DestroyImmediate(linePreviewRT); }
        if (floatingSphereLayer != null) { floatingSphereLayer.Release(); DestroyImmediate(floatingSphereLayer); }
        if (brushTexture != null) DestroyImmediate(brushTexture);
        if (whiteTex != null) DestroyImmediate(whiteTex);
        Cursor.SetCursor(null, Vector2.zero, CursorMode.Auto);
    }

    void InitializeGPUResources()
    {
        if (sphereBrushMat != null) DestroyImmediate(sphereBrushMat);
        if (brushMaterial != null) DestroyImmediate(brushMaterial);
        if (eraserMaterial != null) DestroyImmediate(eraserMaterial);
        if (gridCompositeMat != null) DestroyImmediate(gridCompositeMat);
        if (decalMat != null) DestroyImmediate(decalMat);
        if (transformMat != null) DestroyImmediate(transformMat);

        if (sphereBrushShader != null) sphereBrushMat = new Material(sphereBrushShader);
        if (decalShader != null) decalMat = new Material(decalShader);
        if (transformShader != null) transformMat = new Material(transformShader);
        
        GenerateBrushTexture(); 

        if (brushShader != null) {
            brushMaterial = new Material(brushShader);
            brushMaterial.mainTexture = brushTexture;
        }
        if (eraserShader != null) {
            eraserMaterial = new Material(eraserShader);
            eraserMaterial.mainTexture = brushTexture;
        }
        if (gridCompositeShader != null) {
            gridCompositeMat = new Material(gridCompositeShader);
        }

        if (projectionEffect.panoramaTexture != null)
        {
            if (displayTexture != null) { displayTexture.Release(); DestroyImmediate(displayTexture); }
            Texture source = projectionEffect.panoramaTexture;
            displayTexture = SafeAllocator.RequestRenderTexture(source.width, source.height);
        }
    }

    void Update()
    {
        bool isCtrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
        bool isShift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
        bool isAlt = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);

        if (Input.GetKeyDown(KeyCode.F5)) { SavePanorama(); return; }
        if (Input.GetKeyDown(KeyCode.F6)) { LoadPanorama(); return; }

        HandleToolInput();
        isSnappingActive = false;
        
        if (isEraser != wasEraser) {
            UpdateHardwareCursor();
            wasEraser = isEraser;
        }

        if (HasGridSettingsChanged()) {
            if (layerManager != null) layerManager.compositionDirty = true;
        }

        if (targetTexture == null && !allowCameraMovement) {
            projectionEffect.HideCursor();
            Cursor.SetCursor(null, Vector2.zero, CursorMode.Auto); 
            return;
        }

        Vector2 screenPos = Input.mousePosition;
        Vector2 screenUV = new Vector2(screenPos.x / Screen.width, screenPos.y / Screen.height);
        Vector3 currentP3D = ScreenPointToSphereVector(screenUV);

        bool isSpace = Input.GetKey(KeyCode.Space);
        bool isClick = Input.GetMouseButton(0);
        bool isPainting = isClick && !isSpace && !isCtrl && currentTool != ToolMode.Transform;
        bool shouldSnap = enableSnapping || isShift;

        if (shouldSnap && isPainting && !isAlt) {
            if (Input.GetMouseButtonDown(0)) { strokeStartP3D = currentP3D; lockedAxis = -1; }
            currentP3D = ApplyPerspectiveRuler(currentP3D);
            if (lockedAxis != -1) {
                isSnappingActive = true;
                if (layerManager != null) layerManager.compositionDirty = true;
            }
        }
        else if (lockedAxis != -1) {
            lockedAxis = -1;
            activeTargetVP = Vector3.zero; 
            if (layerManager != null) layerManager.compositionDirty = true;
        }

        Vector2 currentCursorUV = SphereVectorToUV(currentP3D);
        
        if (GUIUtility.hotControl == 0 && targetTexture != null && currentTool != ToolMode.Transform) {
            float currentSize = isEraser ? eraserSize : brushSize;
            Color cursorCol = isEraser ? Color.black : new Color(drawColor.r, drawColor.g, drawColor.b, 1.0f);
            float effectiveSize = GetEffectiveBrushSize(currentSize);
            float radiusUV = (effectiveSize / targetTexture.height) * 0.5f;
            projectionEffect.UpdateCursor(currentCursorUV, radiusUV, cursorCol);
            if (!isEraser && Cursor.visible) UpdateHardwareCursor(); 
        } else {
            projectionEffect.HideCursor();
            if (currentTool == ToolMode.Transform) Cursor.SetCursor(null, Vector2.zero, CursorMode.Auto);
        }

        if (GUIUtility.hotControl != 0) return;
        if (Input.GetMouseButtonDown(0)) lastMousePos = Input.mousePosition;

        bool isNavigation = (isSpace && isClick) || (isClick && targetTexture == null && allowCameraMovement) || (isClick && currentTool == ToolMode.Transform && isSpace);

        if (isNavigation) {
            Vector3 delta = Input.mousePosition - lastMousePos;
            float t = projectionEffect.perspective / 100.0f;
            float damping = Mathf.Lerp(0.1f, 1.0f, t);
            float dx = delta.x * sensitivityMultiplier;
            float dy = delta.y * sensitivityMultiplier;

            if (isCtrl) {
                float proportionalStep = projectionEffect.perspective * 0.05f;
                float zoomChange = dx * zoomSpeed * proportionalStep;
                projectionEffect.perspective = Mathf.Clamp(projectionEffect.perspective - zoomChange, 1f, 100f);
            }
            else if (isShift) { camRoll -= dx * rotateSpeed * damping; ApplyRotation(); }
            else { camYaw -= dx * rotateSpeed * damping; camPitch -= dy * rotateSpeed * damping; ApplyRotation(); }
            lastUvPos = null;
        }
        else if (currentTool == ToolMode.Transform)
        {
            Vector2 guiMousePos = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);

            if (Input.GetMouseButtonDown(0) && !isSpace) {
                activeHandle = GetHandleUnderMouse(guiMousePos);
                lastMousePosTransform = Input.mousePosition;
            }

            if (Input.GetMouseButton(0) && !isSpace && activeHandle != TransformHandle.None)
            {
                if (activeHandle == TransformHandle.Move)
                {
                    // --- GIMBAL LOCK & ROLL FIX FOR PANNING ---
                    
                    // 1. Get the current 3D center of the decal
                    Vector3 decalCenter = Quaternion.Euler(transformRotation) * Vector3.forward;
                    
                    // 2. Find the mouse movement in 3D sphere space
                    Vector2 screenUV_old = new Vector2(lastMousePosTransform.x / Screen.width, lastMousePosTransform.y / Screen.height);
                    Vector2 screenUV_new = new Vector2(Input.mousePosition.x / Screen.width, Input.mousePosition.y / Screen.height);
                    
                    Vector3 oldRay = ScreenPointToSphereVector(screenUV_old);
                    Vector3 newRay = ScreenPointToSphereVector(screenUV_new);
                    
                    if (oldRay != newRay && oldRay.sqrMagnitude > 0 && newRay.sqrMagnitude > 0)
                    {
                        // 3. Move the center point using the exact shortest spherical arc
                        Quaternion deltaRot = Quaternion.FromToRotation(oldRay, newRay);
                        decalCenter = deltaRot * decalCenter;
                        
                        // 4. Explicitly reconstruct Euler angles to prevent roll twisting
                        float currentRoll = transformRotation.z; // Strictly preserve existing roll
                        float pitch = Mathf.Asin(Mathf.Clamp(decalCenter.y, -1f, 1f)) * Mathf.Rad2Deg;
                        float yaw = Mathf.Atan2(decalCenter.x, decalCenter.z) * Mathf.Rad2Deg;
                        
                        // Unity's X-axis rotation is positive-down, so we negate pitch
                        transformRotation = new Vector3(-pitch, yaw, currentRoll);
                    }
                }
                else if (activeHandle == TransformHandle.Rotate)
                {
                    // --- SIMPLIFIED ROTATION ---
                    Vector2? centerScreen = SphereToScreenUV(Quaternion.Euler(transformRotation) * Vector3.forward);
                    if (centerScreen.HasValue)
                    {
                        Vector2 centerPix = new Vector2(centerScreen.Value.x, Screen.height - centerScreen.Value.y);
                        Vector2 lastVec = (Vector2)lastMousePosTransform - centerPix;
                        Vector2 currVec = (Vector2)Input.mousePosition - centerPix;
                        
                        // Negative to fix the shader inversion
                        float angleDelta = -Vector2.SignedAngle(lastVec, currVec);
                        
                        // Directly manipulate the Z axis (Roll) without touching quaternions
                        transformRotation.z += angleDelta;
                    }
                }
                else if (activeHandle.ToString().StartsWith("Scale"))
                {
                    Vector2? centerScreen = SphereToScreenUV(Quaternion.Euler(transformRotation) * Vector3.forward);
                    if (centerScreen.HasValue)
                    {
                        Vector2 centerPix = new Vector2(centerScreen.Value.x, Screen.height - centerScreen.Value.y);
                        float lastDist = Vector2.Distance((Vector2)lastMousePosTransform, centerPix);
                        float currDist = Vector2.Distance((Vector2)Input.mousePosition, centerPix);
                        
                        if (lastDist > 1.0f)
                        {
                            float multiplier = currDist / lastDist;
                            if (isTransformingFlatDecal) {
                                transformScaleFOV = Mathf.Clamp(transformScaleFOV * multiplier, 1f, 175f);
                            } else {
                                transformLayerScale = Mathf.Clamp(transformLayerScale * multiplier, 0.05f, 20f);
                            }
                        }
                    }
                }
                
                if (layerManager != null) layerManager.compositionDirty = true;
                lastMousePosTransform = Input.mousePosition;
            }

            if (Input.GetMouseButtonUp(0)) activeHandle = TransformHandle.None;
        }
        else if (isPainting && targetTexture != null)
        {
            if (!strokeInProgress) {
                if (layerManager != null) layerManager.SaveActiveLayerState();
                strokeInProgress = true;
            }

            if (isAlt) {
                if (Input.GetMouseButtonDown(0)) {
                    lineToolActive = true; lockedAxis = -1; strokeStartP3D = currentP3D;
                    if (enableSnapping || isShift) {
                        lineStartP3D = ApplyPerspectiveRuler(currentP3D);
                        if (lockedAxis != -1) isSnappingActive = true;
                    } else lineStartP3D = currentP3D;
                    lineStartUV = SphereVectorToUV(lineStartP3D);
                    
                    if (linePreviewRT == null || linePreviewRT.width != targetTexture.width || linePreviewRT.height != targetTexture.height) {
                        if (linePreviewRT != null) { linePreviewRT.Release(); DestroyImmediate(linePreviewRT); }
                        linePreviewRT = SafeAllocator.RequestRenderTexture(targetTexture.width, targetTexture.height);
                    }
                    if (linePreviewRT != null) Graphics.Blit(targetTexture, linePreviewRT);
                }
                if (lineToolActive && linePreviewRT != null) {
                    Graphics.Blit(linePreviewRT, targetTexture);
                    Vector3 endP3D = currentP3D;
                    if (enableSnapping || isShift) {
                        strokeStartP3D = lineStartP3D; endP3D = ApplyPerspectiveRuler(currentP3D);
                        if (lockedAxis != -1) isSnappingActive = true;
                    }
                    DrawLineStraight(lineStartP3D, endP3D);
                    if (layerManager != null) layerManager.compositionDirty = true;
                }
            } else {
                if (lastUvPos == null) lastUvPos = currentCursorUV;
                PaintStroke(lastUvPos.Value, currentCursorUV);
                lastUvPos = currentCursorUV;
            }
        } else {
            lineToolActive = false; lastUvPos = null; strokeInProgress = false;
        }

        if (isClick) lastMousePos = Input.mousePosition;
    }

    void OnGUI()
    {
        if (currentTool != ToolMode.Transform) return;

        Vector2[] pts = GetTransformHandlePoints();
        if (pts == null) return; 

        Vector2 pTL = pts[0];
        Vector2 pTR = pts[1];
        Vector2 pBR = pts[2];
        Vector2 pBL = pts[3];
        Vector2 pCenter = pts[4];
        Vector2 pStalk = pts[5];

        Color handleColor = new Color(0.2f, 0.8f, 1.0f, 1.0f); 

        DrawLine(pTL, pTR, 2, handleColor);
        DrawLine(pTR, pBR, 2, handleColor);
        DrawLine(pBR, pBL, 2, handleColor);
        DrawLine(pBL, pTL, 2, handleColor);

        Vector2 pMidTop = (pTL + pTR) / 2f;
        DrawLine(pMidTop, pStalk, 2, handleColor);

        DrawRectHandle(pTL);
        DrawRectHandle(pTR);
        DrawRectHandle(pBR);
        DrawRectHandle(pBL);
        
        DrawRectHandle(pStalk, true);
    }

    private void DrawLine(Vector2 p1, Vector2 p2, float width, Color color)
    {
        Matrix4x4 matrix = GUI.matrix;
        float angle = Mathf.Atan2(p2.y - p1.y, p2.x - p1.x) * Mathf.Rad2Deg;
        float length = Vector2.Distance(p1, p2);
        GUIUtility.RotateAroundPivot(angle, p1);
        GUI.color = color;
        GUI.DrawTexture(new Rect(p1.x, p1.y - width / 2, length, width), whiteTex);
        GUI.matrix = matrix;
        GUI.color = Color.white;
    }

    private void DrawRectHandle(Vector2 center, bool isRotate = false)
    {
        GUI.color = Color.black;
        GUI.DrawTexture(new Rect(center.x - 5, center.y - 5, 10, 10), whiteTex);
        GUI.color = isRotate ? new Color(0.2f, 0.8f, 1.0f) : Color.white;
        GUI.DrawTexture(new Rect(center.x - 3, center.y - 3, 6, 6), whiteTex);
        GUI.color = Color.white;
    }

    private Vector2[] GetTransformHandlePoints()
    {
        float scaleVal = isTransformingFlatDecal ? Mathf.Tan(transformScaleFOV * 0.5f * Mathf.Deg2Rad) : transformLayerScale;
        float aspect = isTransformingFlatDecal && floatingImage != null ? (float)floatingImage.width / floatingImage.height : 1.0f;
        
        Quaternion rot = Quaternion.Euler(transformRotation);
        
        Vector3 cTL = rot * new Vector3(-scaleVal * aspect, scaleVal, 1f).normalized;
        Vector3 cTR = rot * new Vector3(scaleVal * aspect, scaleVal, 1f).normalized;
        Vector3 cBR = rot * new Vector3(scaleVal * aspect, -scaleVal, 1f).normalized;
        Vector3 cBL = rot * new Vector3(-scaleVal * aspect, -scaleVal, 1f).normalized;
        Vector3 cTop = rot * new Vector3(0, scaleVal * 1.3f, 1f).normalized; 
        Vector3 cCenter = rot * Vector3.forward;

        Vector2? sTL = SphereToScreenUV(cTL);
        Vector2? sTR = SphereToScreenUV(cTR);
        Vector2? sBR = SphereToScreenUV(cBR);
        Vector2? sBL = SphereToScreenUV(cBL);
        Vector2? sTop = SphereToScreenUV(cTop);
        Vector2? sCenter = SphereToScreenUV(cCenter);

        if (sTL.HasValue && sTR.HasValue && sBR.HasValue && sBL.HasValue && sTop.HasValue && sCenter.HasValue)
        {
            return new Vector2[] { sTL.Value, sTR.Value, sBR.Value, sBL.Value, sCenter.Value, sTop.Value };
        }
        return null;
    }

    private Vector2? SphereToScreenUV(Vector3 worldDir)
    {
        Vector3 localDir = Quaternion.Inverse(cam.transform.rotation) * worldDir;
        if (localDir.z <= 0.001f) return null; 

        float theta = Mathf.Acos(Mathf.Clamp(localDir.z, -1f, 1f));
        float sinTheta = Mathf.Sin(theta);
        
        Vector2 dir2D = Vector2.zero;
        if (sinTheta > 0.0001f) {
            dir2D.x = localDir.x / sinTheta;
            dir2D.y = -localDir.y / sinTheta; 
        }

        float fisheyeAmt = projectionEffect.fisheyePerspective / 100.0f;
        float t = (projectionEffect.perspective - 1.0f) / 99.0f;
        float minScale = Mathf.Tan(projectionEffect.minFov * 0.5f * Mathf.Deg2Rad);
        float maxScale = Mathf.Tan(projectionEffect.maxFov * 0.5f * Mathf.Deg2Rad);
        float perspScale = Mathf.Lerp(minScale, maxScale, t);
        
        float blend = fisheyeAmt * fisheyeAmt * (3.0f - 2.0f * fisheyeAmt);
        float scaledR = Mathf.Lerp(Mathf.Tan(theta), Mathf.Tan(theta * 0.5f), blend);
        
        float r = scaledR / perspScale;
        Vector2 coord = dir2D * r;
        coord.x /= cam.aspect;
        
        Vector2 uv = (coord * 0.5f) + new Vector2(0.5f, 0.5f);
        return new Vector2(uv.x * Screen.width, (1.0f - uv.y) * Screen.height);
    }

    private TransformHandle GetHandleUnderMouse(Vector2 mousePos)
    {
        Vector2[] pts = GetTransformHandlePoints();
        if (pts == null) return TransformHandle.Move;

        float hitThreshold = 18f; 

        if (Vector2.Distance(mousePos, pts[5]) < hitThreshold) return TransformHandle.Rotate;
        if (Vector2.Distance(mousePos, pts[0]) < hitThreshold) return TransformHandle.ScaleTL;
        if (Vector2.Distance(mousePos, pts[1]) < hitThreshold) return TransformHandle.ScaleTR;
        if (Vector2.Distance(mousePos, pts[2]) < hitThreshold) return TransformHandle.ScaleBR;
        if (Vector2.Distance(mousePos, pts[3]) < hitThreshold) return TransformHandle.ScaleBL;

        if (IsPointInPolygon(mousePos, new Vector2[] { pts[0], pts[1], pts[2], pts[3] })) {
            return TransformHandle.Move;
        }

        return TransformHandle.None;
    }

    private bool IsPointInPolygon(Vector2 p, Vector2[] polygon)
    {
        bool inside = false;
        for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++) {
            if (((polygon[i].y > p.y) != (polygon[j].y > p.y)) &&
                (p.x < (polygon[j].x - polygon[i].x) * (p.y - polygon[i].y) / (polygon[j].y - polygon[i].y) + polygon[i].x)) {
                inside = !inside;
            }
        }
        return inside;
    }

    void UpdateHardwareCursor()
    {
        if (isEraser || currentTool == ToolMode.Transform) {
            Cursor.SetCursor(null, Vector2.zero, CursorMode.Auto);
        } else {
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

        for (int y = 0; y < size; y++) {
            for (int x = 0; x < size; x++) {
                int drawY = size - 1 - y;
                bool inside = false;
                float u = x; float v = drawY;
                if (u >= 0 && v >= 0) {
                    if (u < 18 && v < 18) {
                        if (v >= u * 0.7f) {
                            if (u >= v * 0.7f) {
                                if (u + v < 25) inside = true;
                            }
                        }
                    }
                }
                if (inside) colors[y * size + x] = Color.black;
            }
        }
        
        Color[] borderedColors = (Color[])colors.Clone();
        for (int y = 1; y < size - 1; y++) {
            for (int x = 1; x < size - 1; x++) {
                int idx = y * size + x;
                if (colors[idx].a > 0.9f) {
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

        if (!isCtrl) {
            if (Input.GetKeyDown(KeyCode.B) || Input.GetKeyDown(KeyCode.P) || Input.GetKeyDown(KeyCode.Q)) { isEraser = false; currentTool = ToolMode.Paint; }
            if (Input.GetKeyDown(KeyCode.E)) { isEraser = true; currentTool = ToolMode.Eraser; }
        }

        if (Input.GetKeyDown(KeyCode.G)) {
            if (isShift) gridRotation = cam.transform.eulerAngles;
            else showGrid = !showGrid;
            if (layerManager != null) layerManager.compositionDirty = true;
        }

        if (Input.GetKeyDown(KeyCode.S) && !isCtrl) enableSnapping = !enableSnapping;
        if (Input.GetKeyDown(KeyCode.F)) { useDiagonalSnapping = !useDiagonalSnapping; if (layerManager != null) layerManager.compositionDirty = true; }

        if (Input.GetKeyDown(KeyCode.Z) && isCtrl) {
            if (layerManager != null) {
                if (isShift) layerManager.RedoActiveLayer();
                else layerManager.UndoActiveLayer();
            }
        }

        if (isCtrl && Input.GetKeyDown(KeyCode.I)) {
            string path = SimpleFileBrowser.OpenFile("Import Image");
            if (!string.IsNullOrEmpty(path) && File.Exists(path)) StartCoroutine(LoadImportedImage(path));
        }

        if (isCtrl && Input.GetKeyDown(KeyCode.T)) {
            if (currentTool != ToolMode.Transform && targetTexture != null) {
                if (floatingSphereLayer != null) { floatingSphereLayer.Release(); DestroyImmediate(floatingSphereLayer); }
                floatingSphereLayer = SafeAllocator.RequestRenderTexture(targetTexture.width, targetTexture.height);

                if (floatingSphereLayer != null) {
                    Graphics.Blit(targetTexture, floatingSphereLayer);
                    RenderTexture.active = targetTexture;
                    GL.Clear(true, true, Color.clear);
                    RenderTexture.active = null;

                    isTransformingFlatDecal = false;
                    transformRotation = Vector3.zero;
                    transformLayerScale = 1.0f;
                    currentTool = ToolMode.Transform;
                    if (layerManager != null) layerManager.compositionDirty = true;
                } else {
                    Debug.LogWarning("Transform mode blocked: Insufficient memory.");
                }
            }
        }

        if (currentTool == ToolMode.Transform && Input.GetKeyDown(KeyCode.Return)) {
            CommitFloatingSelection();
            currentTool = ToolMode.Paint;
        }
    }

    IEnumerator LoadImportedImage(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        Texture2D tex = new Texture2D(2, 2);
        tex.LoadImage(bytes);
        tex.wrapMode = TextureWrapMode.Clamp; 
        
        floatingImage = tex;
        isTransformingFlatDecal = true;
        transformRotation = cam.transform.eulerAngles;
        transformScaleFOV = 90.0f; 
        
        currentTool = ToolMode.Transform;
        if (layerManager != null) layerManager.compositionDirty = true;
        yield return null;
    }

    void CommitFloatingSelection()
    {
        if (targetTexture == null) return;
        if (layerManager != null) layerManager.SaveActiveLayerState();

        RenderTexture.active = targetTexture;
        Quaternion rot = Quaternion.Euler(transformRotation);
        Matrix4x4 inverseRot = Matrix4x4.Rotate(Quaternion.Inverse(rot));

        if (isTransformingFlatDecal && floatingImage != null) {
            decalMat.SetTexture("_DecalTex", floatingImage);
            decalMat.SetMatrix("_InverseRotation", inverseRot);
            decalMat.SetFloat("_DecalScale", Mathf.Tan(transformScaleFOV * 0.5f * Mathf.Deg2Rad));
            decalMat.SetFloat("_DecalAspect", (float)floatingImage.width / floatingImage.height);
            decalMat.SetFloat("_Opacity", 1.0f);
            Graphics.Blit(null, targetTexture, decalMat);
        } else if (!isTransformingFlatDecal && floatingSphereLayer != null) {
            transformMat.SetTexture("_TransformTex", floatingSphereLayer);
            transformMat.SetMatrix("_InverseRotation", inverseRot);
            transformMat.SetFloat("_TransformScale", transformLayerScale);
            transformMat.SetFloat("_Opacity", 1.0f);
            Graphics.Blit(null, targetTexture, transformMat);
            floatingSphereLayer.Release();
            DestroyImmediate(floatingSphereLayer);
            floatingSphereLayer = null;
        }

        RenderTexture.active = null;
        if (layerManager != null) layerManager.compositionDirty = true;
    }

    bool HasGridSettingsChanged()
    {
        bool changed = false;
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

        if (displayTexture == null || displayTexture.width != sourceComposite.width || displayTexture.height != sourceComposite.height) {
            if (displayTexture != null) { displayTexture.Release(); DestroyImmediate(displayTexture); }
            displayTexture = SafeAllocator.RequestRenderTexture(sourceComposite.width, sourceComposite.height);
            if (displayTexture == null) return; 
        }

        gridCompositeMat.SetFloat("_UseGrid", showGrid ? 1.0f : 0.0f);
        gridCompositeMat.SetFloat("_ShowDiagonals", (useDiagonalSnapping || showGrid) ? 1.0f : 0.0f);
        float axisToSend = isSnappingActive ? (float)lockedAxis : -1.0f;
        gridCompositeMat.SetFloat("_ActiveAxis", axisToSend);

        if (isSnappingActive) {
            Quaternion gridRot = Quaternion.Euler(gridRotation);
            Vector3 localNormal = Quaternion.Inverse(gridRot) * activeSnapNormal;
            gridCompositeMat.SetVector("_GhostNormal", new Vector4(localNormal.x, localNormal.y, localNormal.z, 1.0f));

            Vector3 localVP = Quaternion.Inverse(gridRot) * activeTargetVP;
            gridCompositeMat.SetVector("_TargetVP", new Vector4(localVP.x, localVP.y, localVP.z, 1.0f));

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
            Matrix4x4 m = Matrix4x4.Rotate(Quaternion.Euler(gridRotation));
            gridCompositeMat.SetVector("_Rot0", m.GetRow(0));
            gridCompositeMat.SetVector("_Rot1", m.GetRow(1));
            gridCompositeMat.SetVector("_Rot2", m.GetRow(2));
        }

        Graphics.Blit(sourceComposite, displayTexture, gridCompositeMat);

        if (currentTool == ToolMode.Transform)
        {
            RenderTexture temp = RenderTexture.GetTemporary(displayTexture.descriptor);
            Graphics.Blit(displayTexture, temp); 
            
            Quaternion rot = Quaternion.Euler(transformRotation);
            Matrix4x4 inverseRot = Matrix4x4.Rotate(Quaternion.Inverse(rot));

            if (isTransformingFlatDecal && floatingImage != null) {
                decalMat.SetTexture("_DecalTex", floatingImage);
                decalMat.SetMatrix("_InverseRotation", inverseRot);
                decalMat.SetFloat("_DecalScale", Mathf.Tan(transformScaleFOV * 0.5f * Mathf.Deg2Rad));
                decalMat.SetFloat("_DecalAspect", (float)floatingImage.width / floatingImage.height);
                decalMat.SetFloat("_Opacity", 0.8f); 
                Graphics.Blit(temp, displayTexture, decalMat);
            } else if (!isTransformingFlatDecal && floatingSphereLayer != null) {
                transformMat.SetTexture("_TransformTex", floatingSphereLayer);
                transformMat.SetMatrix("_InverseRotation", inverseRot);
                transformMat.SetFloat("_TransformScale", transformLayerScale); 
                transformMat.SetFloat("_Opacity", 0.8f);
                Graphics.Blit(temp, displayTexture, transformMat);
            }
            RenderTexture.ReleaseTemporary(temp);
        }

        projectionEffect.overlayTexture = displayTexture;
    }

    Vector3 ApplyPerspectiveRuler(Vector3 currentP)
    {
        Quaternion gridRot = Quaternion.Euler(gridRotation);
        Vector3[] primaryVPs = new Vector3[] { gridRot * Vector3.right, gridRot * Vector3.up, gridRot * Vector3.forward };
        Vector3[] diagonalVPs = new Vector3[] {
            gridRot * new Vector3(1, 1, 0).normalized, gridRot * new Vector3(-1, 1, 0).normalized,
            gridRot * new Vector3(1, 0, 1).normalized, gridRot * new Vector3(-1, 0, 1).normalized,
            gridRot * new Vector3(0, 1, 1).normalized, gridRot * new Vector3(0, -1, 1).normalized
        };

        Vector3[] targetAxes = useDiagonalSnapping ? diagonalVPs : primaryVPs;
        int startIndex = useDiagonalSnapping ? 10 : 0;

        if (lockedAxis == -1) {
            float dist = Vector3.Distance(currentP, strokeStartP3D);
            if (dist > rulerLockThreshold) {
                Vector3 strokeDir = (currentP - strokeStartP3D).normalized;
                float bestDot = -1.0f;
                int bestIndex = -1;
                for(int i=0; i<targetAxes.Length; i++) {
                    Vector3 vp = targetAxes[i];
                    Vector3 planeNormal = Vector3.Cross(strokeStartP3D, vp).normalized;
                    Vector3 tangent = Vector3.Cross(planeNormal, strokeStartP3D).normalized;
                    float dot = Mathf.Abs(Vector3.Dot(strokeDir, tangent));
                    if(dot > bestDot) { bestDot = dot; bestIndex = i; }
                }
                lockedAxis = startIndex + bestIndex;
            } else return currentP;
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
        if (r > 0.0001f) {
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
            rayDir.x = dir2D.x * sinTheta; rayDir.y = -dir2D.y * sinTheta; rayDir.z = cosTheta;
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
        camPitch = rot.x; camYaw = rot.y; camRoll = rot.z;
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
        
        Material currentMat = currentTool == ToolMode.Eraser ? eraserMaterial : sphereBrushMat;
        if (currentMat == null) return;

        RenderTexture.active = targetTexture;
        GL.PushMatrix();
        GL.LoadOrtho();

        float currentSize = currentTool == ToolMode.Eraser ? eraserSize : brushSize;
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

    void DrawLineStraight(Vector3 startP3D, Vector3 endP3D)
    {
        if (targetTexture == null) return;

        Material currentMat = currentTool == ToolMode.Eraser ? eraserMaterial : sphereBrushMat;
        if (currentMat == null) return;

        RenderTexture.active = targetTexture;
        GL.PushMatrix();
        GL.LoadOrtho();

        float currentSize = currentTool == ToolMode.Eraser ? eraserSize : brushSize;
        float effectiveSize = GetEffectiveBrushSize(currentSize);
        float radiusUV = (effectiveSize / targetTexture.height) * 0.5f;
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
        for (int y = 0; y < res; y++) {
            for (int x = 0; x < res; x++) {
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