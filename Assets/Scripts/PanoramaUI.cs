using UnityEngine;

[RequireComponent(typeof(PanoramaProjectionEffect))]
[RequireComponent(typeof(PanoramaPaintGPU))]
public class PanoramaUI : MonoBehaviour
{
    [Header("UI Settings")]
    public float scrollSensitivity = 5.0f;
    public Color uiBackgroundColor = new Color(0, 0, 0, 0.5f);
    public Color textColor = Color.white;
    public Color activeToolColor = Color.green; 

    private PanoramaProjectionEffect projection;
    private PanoramaPaintGPU painter;
    private Camera cam;
    private float fps;
    private float deltaTime = 0.0f;
    
    // Textures for UI
    private Texture2D colorSwatch;
    private Texture2D hueRainbowTexture;
    private GUIStyle hueSliderStyle;

    private bool showUI = true;

    // Dimensions
    private float uiWidth = 450f;
    private float baseHeight = 600f; 
    private float colorPickerHeight = 120f; 
    private float gridControlsHeight = 280f;

    // --- NEW: String states for the text fields to prevent typing bugs ---
    private string rotXStr = "0";
    private string rotYStr = "0";
    private string rotZStr = "0";

    void Start()
    {
        projection = GetComponent<PanoramaProjectionEffect>();
        painter = GetComponent<PanoramaPaintGPU>();
        cam = GetComponent<Camera>();
        
        // 1. Create White Swatch
        colorSwatch = new Texture2D(1, 1);
        colorSwatch.SetPixel(0, 0, Color.white);
        colorSwatch.Apply();

        // 2. Create Rainbow Texture for the Slider
        hueRainbowTexture = new Texture2D(128, 1);
        for (int i = 0; i < 128; i++) {
            hueRainbowTexture.SetPixel(i, 0, Color.HSVToRGB((float)i / 128f, 1, 1));
        }
        hueRainbowTexture.Apply();
    }

    void Update()
    {
        if (Input.GetKeyDown(KeyCode.W)) showUI = !showUI;
                                
        deltaTime += (Time.unscaledDeltaTime - deltaTime) * 0.1f;
        fps = 1.0f / deltaTime;

        float scroll = Input.mouseScrollDelta.y;
        if (Mathf.Abs(scroll) > 0.01f)
        {
            projection.perspective -= scroll * scrollSensitivity;
            projection.perspective = Mathf.Clamp(projection.perspective, 1f, 100f);
        }
    }

    void OnGUI()
    {
        // --- NEW: UN-FOCUS ON ENTER ---
        // Catch the Enter key globally before any text field consumes it
        if (Event.current.type == EventType.KeyDown && (Event.current.keyCode == KeyCode.Return || Event.current.keyCode == KeyCode.KeypadEnter))
        {
            if (GUI.GetNameOfFocusedControl() != "")
            {
                GUI.FocusControl(null); // Drop focus
                Event.current.Use();    // Consume the event so it doesn't trigger other shortcuts
            }
        }

        GUI.backgroundColor = uiBackgroundColor;
        GUI.contentColor = textColor;
        GUI.skin.label.fontSize = 21;

        if (hueSliderStyle == null) {
            hueSliderStyle = new GUIStyle(GUI.skin.horizontalSlider);
            hueSliderStyle.normal.background = hueRainbowTexture;
        }

        if (!showUI)
        {
            GUILayout.BeginArea(new Rect(10, 10, 50, 50));
            DrawLabelWithShadow("[W]");
            GUILayout.EndArea();
            return; 
        }

        bool showGridControls = painter.showGrid || painter.enableSnapping;
        bool showColorPicker = !painter.isEraser; 

        float currentHeight = baseHeight;
        if (showGridControls) currentHeight += gridControlsHeight;
        if (showColorPicker) currentHeight += colorPickerHeight;
        
        float padding = 10;

        GUILayout.BeginArea(new Rect(padding, padding, uiWidth, currentHeight), GUI.skin.box);
        GUILayout.BeginVertical();

        // --- Info ---
        DrawLabelWithShadow($"FPS: {Mathf.CeilToInt(fps)}");
        
        // --- RAM Display ---
        if (MemoryTracker.Instance != null && MemoryFailSafe.Instance != null)
        {
            float ramMB = MemoryTracker.Instance.PrivateMemoryMB;
            float ramPct = MemoryTracker.Instance.RamUsagePercent;
            
            string colorTag = "";
            string endTag = "";

            if (ramPct >= MemoryFailSafe.Instance.criticalBlockPercent) 
            {
                colorTag = "<color=red>";
                endTag = "</color>";
            }
            else if (ramPct >= MemoryFailSafe.Instance.thresholdPercent) 
            {
                colorTag = "<color=yellow>";
                endTag = "</color>";
            }

            DrawLabelWithShadow($"{colorTag}RAM: {ramMB:F1} MB ({ramPct:F1}%){endTag}");
        }

        Vector3 rot = cam.transform.eulerAngles;
        float x = (rot.x > 180) ? rot.x - 360 : rot.x;
        float y = rot.y;
        float z = (rot.z > 180) ? rot.z - 360 : rot.z;
        DrawLabelWithShadow($"ROTATION X: {x:F1}  Y: {y:F1}  Z: {z:F1}");

        DrawLabelWithShadow($"H-FOV: {projection.calculatedHorizontalFOV:F1}  V-FOV: {projection.calculatedVerticalFOV:F1}");
        GUILayout.Space(10);

        // --- Tools Status ---
        GUILayout.BeginHorizontal();
        GUI.color = (!painter.isEraser) ? activeToolColor : textColor;
        GUILayout.Label("Brush: [Q]");
        GUI.color = (painter.isEraser) ? activeToolColor : textColor;
        GUILayout.Label("Eraser: [E]");
        GUI.color = (painter.showGrid) ? activeToolColor : textColor;
        GUILayout.Label("Grid: [G]");
        GUI.color = (painter.enableSnapping) ? activeToolColor : textColor;
        GUILayout.Label("Snap: [S]");
        GUI.color = textColor; 
        GUILayout.EndHorizontal();

        GUILayout.Space(10);
        
        // --- Instructions ---
        DrawLabelWithShadow("Hide Window: [W]"); 
        DrawLabelWithShadow("Undo: [Ctrl+Z]  |  Redo: [Ctrl+Shift+Z]");
        DrawLabelWithShadow("Save: [Ctrl+S]  |  Load: [Ctrl+D]");
        GUILayout.Space(5);
        DrawLabelWithShadow("Temp Snap: Hold [Shift]"); 
        DrawLabelWithShadow("Straight Line: Hold [Alt]"); 

        GUILayout.Space(15);
        
        // --- Controls ---
        DrawLabelWithShadow($"Perspective (Zoom): {projection.perspective:F1}");
        projection.perspective = GUILayout.HorizontalSlider(projection.perspective, 1f, 100f);
        GUILayout.Space(5);

        DrawLabelWithShadow($"Fisheye Distortion: {projection.fisheyePerspective:F1}");
        projection.fisheyePerspective = GUILayout.HorizontalSlider(projection.fisheyePerspective, 0f, 100f);
        GUILayout.Space(5);

        if (painter.isEraser)
        {
            DrawLabelWithShadow($"Eraser Size: {painter.eraserSize:F0}");
            painter.eraserSize = GUILayout.HorizontalSlider(painter.eraserSize, 1f, 200f);
        }
        else
        {
            // --- BRUSH CONTROLS ---
            DrawLabelWithShadow($"Brush Size: {painter.brushSize:F0}");
            painter.brushSize = GUILayout.HorizontalSlider(painter.brushSize, 1f, 200f);
            
            GUILayout.Space(5); 

            Color originalColor = GUI.color;
            if (painter.useSmartBrush) GUI.color = Color.green;
            
            painter.useSmartBrush = GUILayout.Toggle(painter.useSmartBrush, " Smart Brush (Scale with FOV)");
            
            GUI.color = originalColor; 
            GUILayout.Space(5);
            
            // --- COLOR PICKER ---
            GUILayout.BeginVertical(GUI.skin.box);
            DrawLabelWithShadow("Brush Color");
            
            GUILayout.Space(5);
            
            float h, s, v;
            Color.RGBToHSV(painter.drawColor, out h, out s, out v);
            
            GUILayout.BeginHorizontal();
            float newH = GUILayout.HorizontalSlider(h, 0f, 1f, hueSliderStyle, GUI.skin.horizontalSliderThumb);
            GUILayout.EndHorizontal();

            if (Mathf.Abs(newH - h) > 0.001f)
            {
                painter.drawColor = Color.HSVToRGB(newH, 1f, 1f);
            }

            // --- COLOR PREVIEW BOX ---
            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();
            Rect cRect = GUILayoutUtility.GetRect(uiWidth - 40, 20);
            Color oldC = GUI.color;
            GUI.color = painter.drawColor;
            GUI.DrawTexture(cRect, colorSwatch, ScaleMode.StretchToFill);
            GUI.color = oldC;
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Red")) painter.drawColor = Color.red;
            if (GUILayout.Button("Green")) painter.drawColor = Color.green;
            if (GUILayout.Button("Blue")) painter.drawColor = Color.blue;
            if (GUILayout.Button("Black")) painter.drawColor = Color.black;
            GUILayout.EndHorizontal();
            
            GUILayout.EndVertical();
        }

        // --- Grid Controls ---
        if (showGridControls)
        {
            GUILayout.Space(15);
            Color originalColor = GUI.color;
            
            DrawLabelWithShadow($"Grid Subdivisions: {painter.gridSubdivisions}");
            painter.gridSubdivisions = (int)GUILayout.HorizontalSlider(painter.gridSubdivisions, 1, 32);

            DrawLabelWithShadow($"Grid Thickness: {painter.gridThickness:F2}");
            painter.gridThickness = GUILayout.HorizontalSlider(painter.gridThickness, 0.1f, 5.0f); 

            DrawLabelWithShadow($"Grid Opacity: {painter.gridOpacity:F2}");
            painter.gridOpacity = GUILayout.HorizontalSlider(painter.gridOpacity, 0.0f, 1.0f);

            DrawLabelWithShadow($"Grid Falloff (Depth Fade): {painter.gridFalloff:F3}");
            painter.gridFalloff = GUILayout.HorizontalSlider(painter.gridFalloff, 0.001f, 0.5f);

            GUILayout.Space(5);

            GUI.color = Color.cyan;
            if (GUILayout.Button($"Grid Mode: {painter.activeGridAxis.ToString()}"))
            {
                int nextMode = (int)painter.activeGridAxis + 1;
                if (nextMode > 6) nextMode = 0; 
                painter.activeGridAxis = (PanoramaPaintGPU.GridAxisMode)nextMode;
            }

            GUI.color = (painter.useDiagonalSnapping) ? Color.green : textColor;
            painter.useDiagonalSnapping = GUILayout.Toggle(painter.useDiagonalSnapping, " 45° Snap / Diagonals [F]");
            
            GUI.color = (painter.useRotatedGrid) ? Color.green : textColor;
            painter.useRotatedGrid = GUILayout.Toggle(painter.useRotatedGrid, " Custom Grid Rotation [Shift+G]");
            GUI.color = originalColor;

            if (painter.useRotatedGrid)
            {
                GUILayout.Space(5);
                
                // --- NEW COMPACT TEXT FIELD ROW ---
                GUILayout.BeginHorizontal();
                DrawLabelWithShadow("X:", 20);
                painter.gridRotation.x = DrawFloatField("RotX", painter.gridRotation.x, ref rotXStr);
                
                GUILayout.Space(10);
                
                DrawLabelWithShadow("Y:", 20);
                painter.gridRotation.y = DrawFloatField("RotY", painter.gridRotation.y, ref rotYStr);
                
                GUILayout.Space(10);
                
                DrawLabelWithShadow("Z:", 20);
                painter.gridRotation.z = DrawFloatField("RotZ", painter.gridRotation.z, ref rotZStr);
                
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();
                // ----------------------------------
            }
        }

        GUILayout.EndVertical();
        GUILayout.EndArea();
    }

    void DrawLabelWithShadow(string text, float width = -1)
    {
        GUIContent content = new GUIContent(text);
        Rect rect;
        if(width > 0) 
            rect = GUILayoutUtility.GetRect(content, GUI.skin.label, GUILayout.Width(width));
        else 
            rect = GUILayoutUtility.GetRect(content, GUI.skin.label);

        Color old = GUI.color;
        GUI.color = Color.black;
        GUI.Label(new Rect(rect.x + 1, rect.y + 1, rect.width, rect.height), text);
        GUI.color = old;
        GUI.Label(rect, text);
    }

    // --- NEW: Safe Text Field Method for Floats ---
    private float DrawFloatField(string controlName, float currentValue, ref string stringState)
    {
        GUI.SetNextControlName(controlName);
        
        // If this exact text box isn't being typed in right now, force it to match the actual float.
        // This ensures external changes (like undo/redo or UI toggles) update the text properly.
        if (GUI.GetNameOfFocusedControl() != controlName)
        {
            stringState = currentValue.ToString("0.##");
        }

        // Draw the field and capture the raw string
        string newString = GUILayout.TextField(stringState, GUILayout.Width(60));
        stringState = newString;

        // Attempt to parse. InvariantCulture ensures the decimal point is always '.'
        if (float.TryParse(newString, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float result))
        {
            return result;
        }
        
        // If parsing fails (e.g. user typed "-"), return the old value but leave stringState alone so they can finish typing
        return currentValue;
    }
}