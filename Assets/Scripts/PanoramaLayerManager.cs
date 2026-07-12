using UnityEngine;
using UnityEngine.Rendering;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Collections;
using System.Collections.Generic;

using Debug = UnityEngine.Debug; 

[RequireComponent(typeof(PanoramaProjectionEffect))]
[RequireComponent(typeof(PanoramaPaintGPU))]
public class PanoramaLayerManager : MonoBehaviour
{
    [Header("Composition Settings")]
    public Shader compositeShader;
    public Shader onionSkinShader;
    private Material compositeMat;
    private Material onionMat;

    [Header("Performance")]
    [Tooltip("Reduces resolution during playback to ensure smooth framerate.")]
    public bool reduceResolutionOnPlay = true;
    private int fullWidth, fullHeight;

    [Header("Export Settings")]
    public int exportWidth = 1920;
    public int exportHeight = 1080;

    public GroupLayer root;
    public LayerNode activeLayer;
    public int currentFrame = 0;
    public int totalFrames = 24;
    public int fps = 12;
    public bool isPlaying = false;
    public bool loop = true;

    [HideInInspector] public bool ignoreShortcuts = false;
    [HideInInspector] public bool isHoveringGraph = false;
    public bool isExporting = false;

    private PanoramaPaintGPU painter;
    private PanoramaProjectionEffect projector;
    private Camera cam;
    private RenderTexture canvasComposite;
    private float timer;
    public bool compositionDirty = true;

    // --- GLOBAL UNDO SYSTEM ---
    [System.Serializable]
    public class GlobalHistoryState
    {
        public PaintLayer targetLayer;
        public RenderTexture textureSnapshot;
    }

    private List<GlobalHistoryState> globalUndo = new List<GlobalHistoryState>();
    private List<GlobalHistoryState> globalRedo = new List<GlobalHistoryState>();
    public int maxGlobalHistory = 20;

    // --- NEW: transparent-export helpers ---
    private Texture2D transparentDummyTexture;

    private Texture2D GetTransparentTexture()
    {
        if (transparentDummyTexture == null)
        {
            transparentDummyTexture = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            Color32[] pixels = new Color32[16];
            Color32 clear = new Color32(0, 0, 0, 0);
            for (int i = 0; i < pixels.Length; i++) pixels[i] = clear;
            transparentDummyTexture.SetPixels32(pixels);
            transparentDummyTexture.Apply();
        }
        return transparentDummyTexture;
    }

    private bool IsPaperLayerVisible()
    {
        if (root == null) return true;
        foreach (var child in root.children)
        {
            if (child is PaintLayer pl && pl.name == "Paper")
                return pl.isVisible;
        }
        return true; // Paper not found, don't force transparency
    }

    private void DestroyRT(RenderTexture rt)
    {
        if (rt != null) { rt.Release(); DestroyImmediate(rt); }
    }

    // --- Onion Skin Settings ---
    [Header("Onion Skin")]
    public bool onionEnabled = false;
    public bool onionSkinLoop = true;
    [Range(0, 5)] public int onionBefore = 1;
    [Range(0, 5)] public int onionAfter = 1;
    [Range(0f, 1f)] public float onionOpacity = 0.35f;
    public Color onionColorBefore = new Color(0f, 0f, 1f, 1f);  
    public Color onionColorAfter = new Color(0f, 1f, 0f, 1f);   

    private bool showExportPopup = false;
    private float targetHeight = 1080f;
    private int exportFps = 12;

    private int paintCount = 1;
    private int groupCount = 1;
    private int animCount = 1;
    private int camCount = 1;

    // --- NEW: Added BananaPan to export formats ---
    public enum ExportFormat { Sequence, MP4, GIF, BananaPan }
    private bool showBananaPreview = false;
    private RenderTexture bananaPreviewTarget = null;
    private Rect previewWindowRect = new Rect(20, 20, 400, 250);

    // Cache variables to push sub-sampled coordinates to the reticle layout builder safely
    private float currentLivePx = -1f;
    private float currentLivePy = -1f;
    private int liveRenderW = 0;
    private int liveRenderH = 0;

    void Start()
    {
        Application.targetFrameRate = 60;
        QualitySettings.vSyncCount = 1;

        painter = GetComponent<PanoramaPaintGPU>();
        projector = GetComponent<PanoramaProjectionEffect>();
        cam = GetComponent<Camera>();

        if (compositeShader == null) compositeShader = Shader.Find("Sprites/Default");
        compositeMat = new Material(compositeShader);

        if (onionSkinShader == null) onionSkinShader = Shader.Find("Hidden/OnionSkin");
        onionMat = new Material(onionSkinShader);

        InitializeSystem();
    }

    void InitializeSystem()
    {
        if (projector.panoramaTexture != null)
        {
            fullWidth = projector.panoramaTexture.width;
            fullHeight = projector.panoramaTexture.height;
        }
        else
        {
            fullWidth = 2048; fullHeight = 1024;
        }

        root = new GroupLayer("Root");
        PaintLayer defaultL = new PaintLayer("Paper", fullWidth, fullHeight);
        defaultL.EnsureTextureAllocated();

        RenderTexture.active = defaultL.texture;
        GL.Clear(true, true, Color.white);
        RenderTexture.active = null;

        defaultL.parent = root;
        root.children.Add(defaultL);

        AddLayer(LayerType.Paint);

        RebuildCompositeCanvas();

        cam.targetTexture = null;
        compositionDirty = true;
    }

    void RebuildCompositeCanvas()
    {
        if (canvasComposite != null) canvasComposite.Release();

        int w = (isPlaying && reduceResolutionOnPlay) ? fullWidth / 2 : fullWidth;
        int h = (isPlaying && reduceResolutionOnPlay) ? fullHeight / 2 : fullHeight;

        canvasComposite = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32);
        canvasComposite.Create();
    }

    void Update()
    {
        if (activeLayer == null && root != null && root.children.Count > 0)
        {
            activeLayer = root.children[0];
            UpdatePaintTarget(); 
        }
        if (isPlaying)
        {
            timer += Time.deltaTime;
            float interval = 1.0f / fps;

            int catchUpLimit = 0; 

            while (timer >= interval && catchUpLimit < 5) 
            {
                timer -= interval;
                StepFrame(1);
                catchUpLimit++;
            }
            
            if (catchUpLimit >= 5) timer = 0;

            ApplyCameraAnimation(currentFrame);
        }

        if (!ignoreShortcuts && !isExporting && !showExportPopup)
        {
            if (Input.GetKeyDown(KeyCode.Alpha1)) StepFrame(-1);
            if (Input.GetKeyDown(KeyCode.Alpha2)) StepFrame(1);
            if (Input.GetKeyDown(KeyCode.K)) ActionAddKeyframe();
            if (Input.GetKeyDown(KeyCode.A)) JumpToKeyframe(-1);
            if (Input.GetKeyDown(KeyCode.D)) JumpToKeyframe(1);

            if (Input.GetKeyDown(KeyCode.C) && (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)))
            {
                ActionAddCell();
            }
            if (Input.GetKeyDown(KeyCode.Delete)) DeleteActiveLayer();

            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);

            if (ctrl && Input.GetKeyDown(KeyCode.X))
            {
                if (shift)
                {
                    string path = SimpleFileBrowser.SaveFile("Export Full Canvas (Sequence)", "CanvasAnim", "png");
                    if (!string.IsNullOrEmpty(path)) StartCoroutine(ExportSequence(path, true, ExportFormat.Sequence, fullWidth, fullHeight, fps));
                }
                else
                {
                    exportFps = fps;
                    showExportPopup = true;
                }
            }
        }

        if (Input.GetMouseButton(0) && GUIUtility.hotControl == 0 && !ignoreShortcuts) compositionDirty = true;

        UpdatePaintTarget();

        if (compositionDirty)
        {
            RenderComposite();
            compositionDirty = false;
        }
    }

    public void ActionAddCell()
    {
        AnimationLayer animLayer = null;
        if (activeLayer is AnimationLayer al) animLayer = al;
        else if (activeLayer != null && activeLayer.parent is AnimationLayer pal) animLayer = pal;

        if (animLayer == null) { AddLayer(LayerType.Paint); return; }

        if (animLayer.timelineMap.ContainsKey(currentFrame))
        {
            int gap = 1;
            List<int> keys = animLayer.timelineMap.Keys.ToList();
            keys.Sort();
            int currentIndex = keys.IndexOf(currentFrame);
            if (currentIndex > 0)
            {
                int prevFrame = keys[currentIndex - 1];
                gap = currentFrame - prevFrame;
            }
            int targetFrame = currentFrame + gap;
            if (targetFrame >= totalFrames)
            {
                if (loop) targetFrame = targetFrame % totalFrames; else targetFrame = totalFrames - 1;
            }
            currentFrame = targetFrame;
            StepFrame(0);
        }
        AddLayer(LayerType.Paint);
    }

    void RenderComposite()
    {
        if (canvasComposite == null || !canvasComposite.IsCreated()) RebuildCompositeCanvas();

        RenderTexture.active = canvasComposite;
        GL.Clear(true, true, Color.clear);
        RenderTexture.active = null;
        RenderNode(root, canvasComposite, 1.0f);
        
        if (onionEnabled && activeLayer != null)
        {
            AnimationLayer animParent = null;
            if (activeLayer is AnimationLayer al) animParent = al;
            else if (activeLayer.parent is AnimationLayer pl) animParent = pl;

            if (animParent != null && animParent.timelineMap.Count > 0)
            {
                List<int> keys = animParent.timelineMap.Keys.ToList();
                keys.Sort();

                int currentKeyIndex = -1;
                for (int i = 0; i < keys.Count; i++)
                {
                    if (keys[i] <= currentFrame) currentKeyIndex = i;
                    else break;
                }
                
                if (currentKeyIndex == -1 && onionSkinLoop) currentKeyIndex = keys.Count - 1;

                if (currentKeyIndex != -1)
                {
                    int count = keys.Count;

                    void DrawOnion(int keyIndex, float opacityBase, Color tint)
                    {
                        if (onionSkinLoop) keyIndex = (keyIndex % count + count) % count;
                        else if (keyIndex < 0 || keyIndex >= count) return;
                        if (keyIndex == currentKeyIndex) return;

                        int frame = keys[keyIndex];
                        int cellIdx = animParent.timelineMap[frame];
                        
                        if (cellIdx >= 0 && cellIdx < animParent.children.Count)
                        {
                            PaintLayer layer = animParent.children[cellIdx] as PaintLayer;
                            if (layer != null && layer.texture != null)
                            {
                                float weight = Mathf.Clamp01(onionOpacity * opacityBase);
                                BlendLayerWithColor(layer.texture, canvasComposite, weight, tint);
                            }
                        }
                    }

                    for (int i = 1; i <= onionBefore; i++)
                    {
                        float falloff = 1.0f - (i - 1) * 0.2f;
                        DrawOnion(currentKeyIndex - i, falloff, onionColorBefore);
                    }
                    for (int i = 1; i <= onionAfter; i++)
                    {
                        float falloff = 1.0f - (i - 1) * 0.2f;
                        DrawOnion(currentKeyIndex + i, falloff, onionColorAfter);
                    }
                }
            }
        }
        painter.UpdateGridDisplay(canvasComposite);
    }

    void RenderNode(LayerNode node, RenderTexture destination, float parentOpacity)
    {
        if (!node.isVisible) return;
        float currentOpacity = node.opacity * parentOpacity;
        if (currentOpacity <= 0.001f) return;

        if (node is PaintLayer pLayer)
        {
            if (pLayer.texture != null) BlendLayer(pLayer.texture, destination, currentOpacity);
        }
        else if (node is GroupLayer group && !(node is AnimationLayer))
        {
            foreach (var child in group.children) RenderNode(child, destination, currentOpacity);
        }
        else if (node is AnimationLayer animLayer)
        {
            int activeIndex = animLayer.GetActiveCellIndex(currentFrame);
            if (activeIndex != -1 && activeIndex < animLayer.children.Count)
            {
                RenderNode(animLayer.children[activeIndex], destination, currentOpacity);
            }
        }
    }

    void BlendLayer(Texture source, RenderTexture dest, float alpha)
    {
        RenderTexture.active = dest;
        compositeMat.mainTexture = source;
        compositeMat.SetPass(0);
        GL.PushMatrix();
        GL.LoadOrtho();
        GL.Begin(GL.QUADS);
        GL.Color(new Color(1, 1, 1, alpha));
        GL.TexCoord2(0, 0); GL.Vertex3(0, 0, 0);
        GL.TexCoord2(0, 1); GL.Vertex3(0, 1, 0);
        GL.TexCoord2(1, 1); GL.Vertex3(1, 1, 0);
        GL.TexCoord2(1, 0); GL.Vertex3(1, 0, 0);
        GL.End();
        GL.PopMatrix();
        RenderTexture.active = null;
    }

    void BlendLayerWithColor(Texture source, RenderTexture dest, float opacity, Color color)
    {
        RenderTexture.active = dest;
        onionMat.mainTexture = source;
        onionMat.SetColor("_Color", new Color(color.r, color.g, color.b, opacity));
        onionMat.SetPass(0);
        GL.PushMatrix();
        GL.LoadOrtho();
        GL.Begin(GL.QUADS);
        GL.Color(Color.white);
        GL.TexCoord2(0, 0); GL.Vertex3(0, 0, 0);
        GL.TexCoord2(0, 1); GL.Vertex3(0, 1, 0);
        GL.TexCoord2(1, 1); GL.Vertex3(1, 1, 0);
        GL.TexCoord2(1, 0); GL.Vertex3(1, 0, 0);
        GL.End();
        GL.PopMatrix();
        RenderTexture.active = null;
    }

    void UpdatePaintTarget()
    {
        if (isHoveringGraph) { painter.targetTexture = null; painter.allowCameraMovement = false; return; }

        painter.allowCameraMovement = false;
        painter.targetTexture = null;

        if (activeLayer is PaintLayer pl)
        {
            painter.allowCameraMovement = true;
            if (pl.isVisible)
            {
                bool isPaintable = true;
                if (pl.parent is AnimationLayer animParent)
                {
                    int activeIndex = animParent.GetActiveCellIndex(currentFrame);
                    if (activeIndex == -1 || animParent.children[activeIndex] != pl) isPaintable = false;
                }
                if (isPaintable)
                {
                    if (Input.GetMouseButton(0) || Input.GetMouseButtonDown(0)) pl.EnsureTextureAllocated();
                    painter.targetTexture = pl.texture;
                }
            }
        }
        else if (activeLayer is CameraLayer)
        {
            painter.targetTexture = null;
            painter.allowCameraMovement = true;
        }
        else if (activeLayer is GroupLayer || activeLayer is AnimationLayer)
        {
            painter.allowCameraMovement = true;
        }
    }

    void OnGUI()
    {
        if (showExportPopup)
        {
            GUI.Box(new Rect(0, 0, Screen.width, Screen.height), "", GUI.skin.box);
            // Increased height to perfectly fit the new Banana Pan button
            Rect rect = new Rect((Screen.width - 400) / 2, (Screen.height - 380) / 2, 400, 380);
            GUI.Window(99, rect, DrawExportWindow, "Export Camera View");
        }
        if (isExporting) GUI.Label(new Rect(20, 20, 300, 50), "EXPORTING...", new GUIStyle(GUI.skin.label) { fontSize = 30, fontStyle = FontStyle.Bold, normal = { textColor = Color.red } });
        // --- DRAW LIVE EXPORT PREVIEW WINDOW (SAFELY BOUNDED & CENTERED) ---
        if (showBananaPreview && bananaPreviewTarget != null)
        {
            float aspect = (float)bananaPreviewTarget.width / bananaPreviewTarget.height;
            
            // 1. Establish the maximum safe footprint your window can occupy on screen (70% max)
            float maxSafeWidth = Screen.width * 0.7f;
            float maxSafeHeight = Screen.height * 0.7f;

            // 2. Mathematically fit the canvas aspect ratio inside that safe box bounding container
            float windowW = maxSafeWidth;
            float windowH = (windowW / aspect) + 30f; // 30px offset banner for header layout

            // If the calculated height overflows our vertical limit, scale down using height as the anchor instead
            if (windowH > maxSafeHeight)
            {
                windowH = maxSafeHeight;
                windowW = (windowH - 30f) * aspect;
            }

            // 3. Center the dynamically scaled window perfectly on your screen
            previewWindowRect = new Rect(
                (Screen.width - windowW) * 0.5f, 
                (Screen.height - windowH) * 0.5f, 
                windowW, 
                windowH
            );

            GUI.Window(100, previewWindowRect, id => {
                Rect textureArea = new Rect(10, 25, previewWindowRect.width - 20, previewWindowRect.height - 35);
                
                // Draw checker background box layout
                GUI.Box(textureArea, "", GUI.skin.box); 
                
                // Render the live stitching canvas progress texture pass
                GUI.DrawTexture(textureArea, bananaPreviewTarget, ScaleMode.StretchToFill, true);
                
                // --- DYNAMIC RED WINDOW RETICLE ---
                if (currentLivePx >= 0 && currentLivePy >= 0 && liveRenderW > 0 && liveRenderH > 0)
                {
                    // Calculate a mapping scale from raw pixels to interface rendering dimensions
                    float scaleX = textureArea.width / bananaPreviewTarget.width;
                    float scaleY = textureArea.height / bananaPreviewTarget.height;

                    // Map texture space bounds directly to relative OnGUI viewport dimensions
                    float rectX = textureArea.x + (currentLivePx * scaleX);
                    // Invert Y axis layout structure since GUI space reads 0 at top and texture space reads 0 at bottom
                    float rectY = textureArea.y + ((bananaPreviewTarget.height - currentLivePy - liveRenderH) * scaleY);
                    float rectW = liveRenderW * scaleX;
                    float rectH = liveRenderH * scaleY;

                    Rect reticleRect = new Rect(rectX, rectY, rectW, rectH);

                    // Force draw an empty box layout frame with crisp red outlines
                    Color oldColor = GUI.color;
                    GUI.color = Color.red;
                    
                    GUI.DrawTexture(new Rect(reticleRect.x, reticleRect.y, reticleRect.width, 2f), Texture2D.whiteTexture); // Top Frame
                    GUI.DrawTexture(new Rect(reticleRect.x, reticleRect.yMax - 2f, reticleRect.width, 2f), Texture2D.whiteTexture); // Bottom Frame
                    GUI.DrawTexture(new Rect(reticleRect.x, reticleRect.y, 2f, reticleRect.height), Texture2D.whiteTexture); // Left Frame
                    GUI.DrawTexture(new Rect(reticleRect.xMax - 2f, reticleRect.y, 2f, reticleRect.height), Texture2D.whiteTexture); // Right Frame
                    
                    GUI.color = oldColor;
                }
            }, "Live Stitching");
        }
    }

    void DrawExportWindow(int id)
    {
        GUILayout.BeginVertical(); GUILayout.Space(15);
        GUILayout.Label("Choose Format:", new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold }); GUILayout.Space(5);
        if (GUILayout.Button("Image Sequence (PNG)", GUILayout.Height(25))) InitiateExport(ExportFormat.Sequence);
        if (GUILayout.Button("Video (MP4)", GUILayout.Height(25))) InitiateExport(ExportFormat.MP4);
        if (GUILayout.Button("Animated GIF", GUILayout.Height(25))) InitiateExport(ExportFormat.GIF);
        
        // --- NEW BUTTON: BANANA PAN ---
        if (GUILayout.Button("Banana Pan (Giant 2D Image)", GUILayout.Height(25))) InitiateExport(ExportFormat.BananaPan);

        GUILayout.Space(15); GUILayout.Label("Export Resolution (16:9)", new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold });
        int h = Mathf.RoundToInt(targetHeight); int w = Mathf.RoundToInt(h * (16.0f / 9.0f)); if (w % 2 != 0) w++; if (h % 2 != 0) h++;
        GUILayout.Label($"{w} x {h}", new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 16 });
        targetHeight = GUILayout.HorizontalSlider(targetHeight, 360f, 2160f);
        GUILayout.Space(15); GUILayout.Label($"Frame Rate: {exportFps} FPS", new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold });
        exportFps = Mathf.RoundToInt(GUILayout.HorizontalSlider((float)exportFps, 1f, 60f));
        GUILayout.BeginHorizontal();
        if (GUILayout.Button("12", GUILayout.Width(30))) exportFps = 12; if (GUILayout.Button("24", GUILayout.Width(30))) exportFps = 24;
        if (GUILayout.Button("30", GUILayout.Width(30))) exportFps = 30; if (GUILayout.Button("60", GUILayout.Width(30))) exportFps = 60;
        GUILayout.EndHorizontal(); GUILayout.Space(10);
        if (GUILayout.Button("Cancel", GUILayout.Height(20))) showExportPopup = false;
        GUILayout.EndVertical();
    }

    void InitiateExport(ExportFormat format)
    {
        showExportPopup = false; 
        string ext = format == ExportFormat.MP4 ? "mp4" : (format == ExportFormat.GIF ? "gif" : "png");
        string title = "Save " + format.ToString(); 
        string path = SimpleFileBrowser.SaveFile(title, "MyAnimation", ext);
        
        if (!string.IsNullOrEmpty(path))
        {
            int h = Mathf.RoundToInt(targetHeight); 
            int w = Mathf.RoundToInt(h * (16.0f / 9.0f)); 
            if (w % 2 != 0) w++; if (h % 2 != 0) h++;
            
            // Branch to the new massive canvas builder if requested
            if (format == ExportFormat.BananaPan)
            {
                StartCoroutine(ExportBananaPanCoroutine(path, w, h));
            }
            else
            {
                StartCoroutine(ExportSequence(path, false, format, w, h, exportFps));
            }
        }
    }

    IEnumerator ExportSequence(string fullPath, bool exportCanvas, ExportFormat format, int renderW, int renderH, int targetFps)
    {
        isExporting = true; bool wasPlaying = isPlaying; isPlaying = false;
        RenderTexture tempCameraRT = null;
        RebuildCompositeCanvas();

        // --- NEW: hide the panorama background (transparent bg) if Paper layer is disabled ---
        bool hidePanoramaBackground = !exportCanvas && !IsPaperLayerVisible();
        Texture originalPanoramaTexture = null;
        CameraClearFlags originalClearFlags = cam.clearFlags;
        Color originalBackgroundColor = cam.backgroundColor;

        if (hidePanoramaBackground)
        {
            originalPanoramaTexture = projector.panoramaTexture;
            projector.panoramaTexture = GetTransparentTexture();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0f, 0f, 0f, 0f);
        }

        try
        {
            string finalDirectory = Path.GetDirectoryName(fullPath); string fileName = Path.GetFileNameWithoutExtension(fullPath);
            string saveFolder = (format == ExportFormat.Sequence) ? Path.Combine(finalDirectory, fileName + "_Sequence") : Path.Combine(Application.temporaryCachePath, "RenderTemp");
            if (Directory.Exists(saveFolder)) Directory.Delete(saveFolder, true); Directory.CreateDirectory(saveFolder);
            if (!exportCanvas) { tempCameraRT = new RenderTexture(renderW, renderH, 24, RenderTextureFormat.ARGB32); }
            RenderTexture sourceRT = exportCanvas ? canvasComposite : tempCameraRT;
            int w = sourceRT.width; int h = sourceRT.height;

            for (int f = 0; f < totalFrames; f++)
            {
                currentFrame = f; ApplyCameraAnimation(currentFrame);
                AnimationLayer al = GetActiveAnimationLayer(); if (al != null) AutoSelectLayerForFrame(al);
                RenderComposite();
                if (!exportCanvas) { var prevTarget = cam.targetTexture; cam.targetTexture = tempCameraRT; cam.Render(); cam.targetTexture = prevTarget; }
                var req = AsyncGPUReadback.Request(sourceRT, 0, TextureFormat.RGBA32);
                while (!req.done) yield return null;
                if (!req.hasError) { byte[] bytes = ImageConversion.EncodeArrayToPNG(req.GetData<byte>().ToArray(), sourceRT.graphicsFormat, (uint)w, (uint)h); string framePath = Path.Combine(saveFolder, $"frame_{f:D4}.png"); File.WriteAllBytes(framePath, bytes); }
            }

            if (format == ExportFormat.MP4 || format == ExportFormat.GIF)
            {
                string ffmpegPath = Path.Combine(Application.streamingAssetsPath, "ffmpeg.exe");
                if (!File.Exists(ffmpegPath)) ffmpegPath = Path.Combine(Application.streamingAssetsPath, "bin", "ffmpeg.exe");
                if (File.Exists(ffmpegPath))
                {
                    string inputPattern = Path.Combine(saveFolder, "frame_%04d.png").Replace("\\", "/"); string safeOutput = fullPath.Replace("\\", "/");
                    string args = ""; if (format == ExportFormat.MP4) args = $"-framerate {targetFps} -i \"{inputPattern}\" -c:v libx264 -pix_fmt yuv420p -vf \"scale=trunc(iw/2)*2:trunc(ih/2)*2\" \"{safeOutput}\" -y"; else args = $"-framerate {targetFps} -i \"{inputPattern}\" -vf \"split[s0][s1];[s0]palettegen[p];[s1][p]paletteuse\" \"{safeOutput}\" -y";
                    ProcessStartInfo psi = new ProcessStartInfo(); psi.FileName = ffmpegPath; psi.Arguments = args; psi.UseShellExecute = false; psi.CreateNoWindow = true;
                    Process p = Process.Start(psi); p.WaitForExit();
                }
            }
            if (format == ExportFormat.Sequence) Application.OpenURL("file://" + saveFolder); else Application.OpenURL("file://" + finalDirectory);
        }
        finally
        {
            if (tempCameraRT != null) { cam.targetTexture = null; tempCameraRT.Release(); Destroy(tempCameraRT); }

            // --- NEW: restore panorama background/camera clear state ---
            if (hidePanoramaBackground)
            {
                projector.panoramaTexture = originalPanoramaTexture;
                cam.clearFlags = originalClearFlags;
                cam.backgroundColor = originalBackgroundColor;
            }

            isExporting = false; isPlaying = wasPlaying;
        }
    }
    // --- HELPER: Calculates camera momentum to smear the frame off the canvas ---
    float GetExtrapolatedValue(AnimationCurve curve, float t, int maxFrame, float fallback)
    {
        if (curve == null || curve.length == 0) return fallback;
        if (t >= 0 && t <= maxFrame) return curve.Evaluate(t);
        
        if (t > maxFrame) {
            float lastVal = curve.Evaluate(maxFrame);
            float prevVal = curve.Evaluate(Mathf.Max(0, maxFrame - 1f)); 
            float velocity = lastVal - prevVal;
            return lastVal + velocity * (t - maxFrame);
        } else { 
            // Negative t (Start of timeline)
            float firstVal = curve.Evaluate(0);
            float nextVal = curve.Evaluate(Mathf.Min(maxFrame, 1f));
            float velocity = nextVal - firstVal;
            return firstVal + velocity * (t - 0);
        }
    }

    void ApplyExtrapolatedCamera(CameraLayer camLayer, float frame, int maxF)
    {
        float p = GetExtrapolatedValue(camLayer.curvePitch, frame, maxF, cam.transform.localEulerAngles.x); 
        float y = GetExtrapolatedValue(camLayer.curveYaw, frame, maxF, cam.transform.localEulerAngles.y);
        float r = GetExtrapolatedValue(camLayer.curveRoll, frame, maxF, cam.transform.localEulerAngles.z); 
        
        float z = GetExtrapolatedValue(camLayer.curveZoom, frame, maxF, projector.perspective); 
        float fv = GetExtrapolatedValue(camLayer.curveFisheye, frame, maxF, projector.fisheyePerspective);
        
        cam.transform.localEulerAngles = new Vector3(p, y, r); 
        projector.perspective = z; 
        projector.fisheyePerspective = fv; 
        painter.SyncCameraFromTransform();
    }

    // --- THE UPGRADED BANANA PAN / SLIT-SCAN EXPORTER ---
// --- THE UPGRADED BANANA PAN / SLIT-SCAN EXPORTER ---
// --- THE UPGRADED BANANA PAN / SLIT-SCAN EXPORTER ---
    // --- THE UPGRADED BANANA PAN / SLIT-SCAN EXPORTER ---
// --- THE UPGRADED BANANA PAN / SLIT-SCAN EXPORTER ---
    IEnumerator ExportBananaPanCoroutine(string fullPath, int renderW, int renderH)
    {
        isExporting = true; 
        bool wasPlaying = isPlaying; 
        isPlaying = false;
        
        RenderTexture tempCameraRT = null;
        RenderTexture massiveRT = null;
        RenderTexture flattenRT = null; 
        RebuildCompositeCanvas();

        try
        {
            CameraLayer camLayer = FindCameraLayer();
            if (camLayer == null)
            {
                Debug.LogWarning("Banana Pan export requires an active Camera Layer with animation.");
                yield break;
            }

            int maxF = totalFrames - 1;
            ApplyExtrapolatedCamera(camLayer, 0, maxF);

            tempCameraRT = new RenderTexture(renderW, renderH, 24, RenderTextureFormat.ARGB32);
            var initialPrevTarget = cam.targetTexture;
            cam.targetTexture = tempCameraRT;
            cam.Render();
            cam.targetTexture = initialPrevTarget;

            float vFov = projector.calculatedVerticalFOV;
            float hFov = projector.calculatedHorizontalFOV;
            if (vFov <= 0.1f) vFov = cam.fieldOfView;
            if (hFov <= 0.1f) hFov = 2f * Mathf.Atan(Mathf.Tan(vFov * Mathf.Deg2Rad * 0.5f) * ((float)renderW / renderH)) * Mathf.Rad2Deg;
            
            float mappingScaleX = 1.0f; 
            float mappingScaleY = 1.0f; 
            
            float ppdX = (renderW / hFov) * mappingScaleX;
            float ppdY = (renderH / vFov) * mappingScaleY;

            float scaledHW = (renderW * 0.5f) * mappingScaleX;
            float scaledHH = (renderH * 0.5f) * mappingScaleY;

            float minYaw = float.MaxValue, minPitch = float.MaxValue;
            for (int f = 0; f <= maxF; f++) {
                minYaw = Mathf.Min(minYaw, camLayer.curveYaw.Evaluate(f));
                minPitch = Mathf.Min(minPitch, camLayer.curvePitch.Evaluate(f));
            }

            float minPx = float.MaxValue, maxPx = float.MinValue;
            float minPy = float.MaxValue, maxPy = float.MinValue;

            for (int f = 0; f <= maxF; f++)
            {
                float y = camLayer.curveYaw.Evaluate(f);
                float p = camLayer.curvePitch.Evaluate(f);
                float r = camLayer.curveRoll.Evaluate(f);

                float px = (y - minYaw) * ppdX;
                float py = (p - minPitch) * ppdY;
                
                float cx = px + scaledHW;
                float cy = py + scaledHH;

                float rRad = -r * Mathf.Deg2Rad;
                float cosR = Mathf.Cos(rRad);
                float sinR = Mathf.Sin(rRad);

                float[] cornersX = {
                    cx + (-scaledHW * cosR - -scaledHH * sinR), cx + (-scaledHW * cosR -  scaledHH * sinR),
                    cx + ( scaledHW * cosR -  scaledHH * sinR), cx + ( scaledHW * cosR - -scaledHH * sinR)
                };
                float[] cornersY = {
                    cy + (-scaledHW * sinR + -scaledHH * cosR), cy + (-scaledHW * sinR +  scaledHH * cosR),
                    cy + ( scaledHW * sinR +  scaledHH * cosR), cy + ( scaledHW * sinR + -scaledHH * cosR)
                };

                minPx = Mathf.Min(minPx, Mathf.Min(cornersX));
                maxPx = Mathf.Max(maxPx, Mathf.Max(cornersX));
                minPy = Mathf.Min(minPy, Mathf.Min(cornersY));
                maxPy = Mathf.Max(maxPy, Mathf.Max(cornersY));
            }

            int massiveW = Mathf.CeilToInt(maxPx - minPx) + 4;
            int massiveH = Mathf.CeilToInt(maxPy - minPy) + 4;

            // --- THE FIX: Removed renderW minimum limit so the canvas can shrink properly ---
            massiveW = Mathf.Clamp(massiveW, 64, 16384);
            massiveH = Mathf.Clamp(massiveH, 64, 16384);

            float shiftX = -minPx + 2f;
            float shiftY = -minPy + 2f;

            massiveRT = new RenderTexture(massiveW, massiveH, 0, RenderTextureFormat.ARGBHalf);
            massiveRT.Create();
            
            RenderTexture.active = massiveRT;
            GL.Clear(true, true, Color.clear);
            RenderTexture.active = null;

            bananaPreviewTarget = massiveRT;
            showBananaPreview = true;

            Material stampMat = new Material(Shader.Find("Sprites/Default"));

            int subSteps = 100;       
            float stampAlpha = 0.1f; 

            float startYawVel = Mathf.Abs(camLayer.curveYaw.Evaluate(1) - camLayer.curveYaw.Evaluate(0));
            float startPitchVel = Mathf.Abs(camLayer.curvePitch.Evaluate(1) - camLayer.curvePitch.Evaluate(0));
            float finalYawVel = Mathf.Abs(camLayer.curveYaw.Evaluate(maxF) - camLayer.curveYaw.Evaluate(Mathf.Max(0, maxF - 1)));
            float finalPitchVel = Mathf.Abs(camLayer.curvePitch.Evaluate(maxF) - camLayer.curvePitch.Evaluate(Mathf.Max(0, maxF - 1)));
            
            float maxStartVel = Mathf.Max(startYawVel * ppdX, startPitchVel * ppdY);
            float maxEndVel = Mathf.Max(finalYawVel * ppdX, finalPitchVel * ppdY);
            
            int overshootStart = maxStartVel > 0.1f ? Mathf.Clamp(Mathf.CeilToInt(Mathf.Max(renderW, renderH) / maxStartVel), 5, 200) : 0;
            int overshootEnd = maxEndVel > 0.1f ? Mathf.Clamp(Mathf.CeilToInt(Mathf.Max(renderW, renderH) / maxEndVel), 5, 200) : 0;

            for (int f = -overshootStart; f <= maxF + overshootEnd; f++)
            {
                currentFrame = Mathf.Clamp(f, 0, maxF); 
                AnimationLayer al = GetActiveAnimationLayer(); 
                if (al != null) AutoSelectLayerForFrame(al);

                for (int s = 0; s < subSteps; s++)
                {
                    float subFrame = f + ((float)s / subSteps);
                    
                    ApplyExtrapolatedCamera(camLayer, subFrame, maxF);
                    RenderComposite();
                    
                    var prevTarget = cam.targetTexture; 
                    cam.targetTexture = tempCameraRT; 
                    cam.Render(); 
                    cam.targetTexture = prevTarget;

                    float yaw = GetExtrapolatedValue(camLayer.curveYaw, subFrame, maxF, cam.transform.localEulerAngles.y);
                    float pitch = GetExtrapolatedValue(camLayer.curvePitch, subFrame, maxF, cam.transform.localEulerAngles.x);
                    float roll = GetExtrapolatedValue(camLayer.curveRoll, subFrame, maxF, cam.transform.localEulerAngles.z);
                    
                    float px = (yaw - minYaw) * ppdX;
                    float py = (pitch - minPitch) * ppdY;
                    
                    float cx = px + scaledHW;
                    float cy = py + scaledHH;

                    if (f >= 0 && f <= maxF) {
                        // --- UI RETICLE FIX: Matches exactly to the squashed boundary box ---
                        currentLivePx = cx - scaledHW + shiftX;
                        currentLivePy = cy - scaledHH + shiftY;
                        liveRenderW = Mathf.RoundToInt(renderW * mappingScaleX);
                        liveRenderH = Mathf.RoundToInt(renderH * mappingScaleY);
                    }

                    float rRad = -roll * Mathf.Deg2Rad;
                    float cosR = Mathf.Cos(rRad), sinR = Mathf.Sin(rRad);

                    Vector3 vBL = new Vector3(cx + (-scaledHW * cosR - -scaledHH * sinR), cy + (-scaledHW * sinR + -scaledHH * cosR), 0);
                    Vector3 vTL = new Vector3(cx + (-scaledHW * cosR -  scaledHH * sinR), cy + (-scaledHW * sinR +  scaledHH * cosR), 0);
                    Vector3 vTR = new Vector3(cx + ( scaledHW * cosR -  scaledHH * sinR), cy + ( scaledHW * sinR +  scaledHH * cosR), 0);
                    Vector3 vBR = new Vector3(cx + ( scaledHW * cosR - -scaledHH * sinR), cy + ( scaledHW * sinR + -scaledHH * cosR), 0);

                    vBL.x += shiftX; vBL.y += shiftY;
                    vTL.x += shiftX; vTL.y += shiftY;
                    vTR.x += shiftX; vTR.y += shiftY;
                    vBR.x += shiftX; vBR.y += shiftY;

                    RenderTexture.active = massiveRT;
                    stampMat.mainTexture = tempCameraRT;
                    stampMat.SetPass(0);
                    
                    GL.PushMatrix();
                    GL.LoadPixelMatrix(0, massiveW, 0, massiveH);
                    GL.Begin(GL.QUADS);
                    
                    GL.Color(new Color(1f, 1f, 1f, stampAlpha)); 
                    GL.TexCoord2(0, 0); GL.Vertex3(vBL.x, vBL.y, 0); 
                    GL.TexCoord2(0, 1); GL.Vertex3(vTL.x, vTL.y, 0); 
                    GL.TexCoord2(1, 1); GL.Vertex3(vTR.x, vTR.y, 0); 
                    GL.TexCoord2(1, 0); GL.Vertex3(vBR.x, vBR.y, 0); 
                    
                    GL.End();
                    GL.PopMatrix();
                    RenderTexture.active = null;
                }

                yield return null; 
            }

            flattenRT = new RenderTexture(massiveW, massiveH, 0, RenderTextureFormat.ARGB32);
            flattenRT.Create();
            Graphics.Blit(massiveRT, flattenRT); 

            var req = AsyncGPUReadback.Request(flattenRT, 0, TextureFormat.RGBA32);
            while (!req.done) yield return null;

            if (!req.hasError) 
            { 
                byte[] bytes = ImageConversion.EncodeArrayToPNG(req.GetData<byte>().ToArray(), flattenRT.graphicsFormat, (uint)massiveW, (uint)massiveH); 
                File.WriteAllBytes(fullPath, bytes); 
                
                Application.OpenURL("file://" + Path.GetDirectoryName(fullPath));
            }
            
            Destroy(stampMat);
        }
        finally
        {
            if (tempCameraRT != null) { cam.targetTexture = null; tempCameraRT.Release(); Destroy(tempCameraRT); }
            if (massiveRT != null) { massiveRT.Release(); Destroy(massiveRT); }
            if (flattenRT != null) { flattenRT.Release(); Destroy(flattenRT); } 
            
            showBananaPreview = false;
            bananaPreviewTarget = null;
            currentLivePx = -1f;
            currentLivePy = -1f;
            liveRenderW = 0;
            liveRenderH = 0;
            
            isExporting = false; 
            isPlaying = wasPlaying;
            compositionDirty = true;
        }
    }

    public void ActionAddKeyframe() { AddCameraKeyframe(); }
    public void ActionRemoveKeyframe()
    {
        CameraLayer camLayer = FindCameraLayer();
        if (camLayer != null)
        {
            RemoveKey(camLayer.curvePitch, currentFrame); RemoveKey(camLayer.curveYaw, currentFrame);
            RemoveKey(camLayer.curveRoll, currentFrame); RemoveKey(camLayer.curveZoom, currentFrame);
            RemoveKey(camLayer.curveFisheye, currentFrame);
        }
    }
    void RemoveKey(AnimationCurve curve, float time) { for (int i = 0; i < curve.keys.Length; i++) { if (Mathf.Approximately(curve.keys[i].time, time)) { curve.RemoveKey(i); break; } } }
    public void MoveActiveLayerUp() => MoveLayerIndex(activeLayer, 1);
    public void MoveActiveLayerDown() => MoveLayerIndex(activeLayer, -1);
    public void MoveLayerIndex(LayerNode node, int direction)
    {
        if (node == null || node.parent == null) return; GroupLayer parent = (GroupLayer)node.parent;
        int idx = parent.children.IndexOf(node); int newIdx = idx + direction;
        if (newIdx >= 0 && newIdx < parent.children.Count)
        {
            if (parent is AnimationLayer animParent)
            {
                List<int> keys = new List<int>(animParent.timelineMap.Keys);
                foreach (int f in keys) { if (animParent.timelineMap[f] == idx) animParent.timelineMap[f] = newIdx; else if (animParent.timelineMap[f] == newIdx) animParent.timelineMap[f] = idx; }
            }
            parent.children.RemoveAt(idx); parent.children.Insert(newIdx, node); compositionDirty = true;
        }
    }
    public void MoveActiveLayerIn()
    {
        if (activeLayer == null || activeLayer.parent == null) return; GroupLayer parent = (GroupLayer)activeLayer.parent;
        int idx = parent.children.IndexOf(activeLayer);
        if (idx + 1 < parent.children.Count)
        {
            LayerNode targetGroup = parent.children[idx + 1];
            if (targetGroup is GroupLayer group)
            {
                if (parent is AnimationLayer animParent) RemoveFromAnimTimeline(animParent, idx);
                parent.children.Remove(activeLayer); group.children.Insert(0, activeLayer); activeLayer.parent = group; group.expanded = true; compositionDirty = true;
            }
        }
    }
    public void MoveActiveLayerOut()
    {
        if (activeLayer == null || activeLayer.parent == null) return; GroupLayer currentParent = (GroupLayer)activeLayer.parent;
        if (currentParent == root || currentParent.parent == null) return;
        GroupLayer grandParent = (GroupLayer)currentParent.parent; int parentIdx = grandParent.children.IndexOf(currentParent);
        int currentIdx = currentParent.children.IndexOf(activeLayer);
        if (currentParent is AnimationLayer animParent) RemoveFromAnimTimeline(animParent, currentIdx);
        currentParent.children.Remove(activeLayer); grandParent.children.Insert(parentIdx, activeLayer); activeLayer.parent = grandParent; compositionDirty = true;
    }
    void RemoveFromAnimTimeline(AnimationLayer anim, int removedIndex)
    {
        List<int> frames = new List<int>(anim.timelineMap.Keys);
        foreach (int f in frames) { int idx = anim.timelineMap[f]; if (idx == removedIndex) anim.timelineMap.Remove(f); else if (idx > removedIndex) anim.timelineMap[f] = idx - 1; }
    }
    public void AddLayer(LayerType type)
    {
        int w = fullWidth; int h = fullHeight;
        LayerNode newNode = null;
        switch (type)
        {
            case LayerType.Paint: 
                if (!SafeAllocator.CanAllocate())
                {
                    Debug.LogWarning("Cannot create new Paint Layer. RAM is critically full.");
                    return; 
                }
                newNode = new PaintLayer($"Layer {paintCount++}", w, h); 
                break;
            case LayerType.Folder: newNode = new GroupLayer($"Folder {groupCount++}"); break;
            case LayerType.Animation: newNode = new AnimationLayer($"Anim {animCount++}"); break;
            case LayerType.Camera: newNode = new CameraLayer($"Cam {camCount++}"); break;
        }
        if (newNode == null) return; GroupLayer targetGroup = root;
        if (activeLayer != null) { if (activeLayer is GroupLayer group) targetGroup = group; else if (activeLayer.parent is GroupLayer parentGroup) targetGroup = parentGroup; }
        newNode.parent = targetGroup; targetGroup.children.Add(newNode);
        if (targetGroup is AnimationLayer animLayer) { int childIndex = targetGroup.children.Count - 1; animLayer.SetCell(currentFrame, childIndex); newNode.name = (childIndex + 1).ToString(); }
        activeLayer = newNode; compositionDirty = true;
    }
    public void DeleteActiveLayer()
    {
        if (activeLayer == null || activeLayer == root) return; LayerNode nodeToDelete = activeLayer; PurgeHistoryRecursive(nodeToDelete); GroupLayer parent = (GroupLayer)nodeToDelete.parent;
        int idx = parent.children.IndexOf(nodeToDelete); if (idx == -1) return; nodeToDelete.Cleanup();
        if (parent is AnimationLayer animParent) RemoveFromAnimTimeline(animParent, idx);
        parent.children.Remove(nodeToDelete);
        if (parent.children.Count > 0) activeLayer = parent.children[Mathf.Clamp(idx - 1, 0, parent.children.Count - 1)]; else activeLayer = parent; compositionDirty = true;
    }
    public void AddCameraKeyframe()
    {
        CameraLayer camLayer = FindCameraLayer(); if (camLayer == null) return;
        
        Vector3 rot = cam.transform.eulerAngles;
        
        float unwrappedPitch = GetUnwrappedAngle(camLayer.curvePitch, rot.x);
        float unwrappedYaw   = GetUnwrappedAngle(camLayer.curveYaw, rot.y);
        float unwrappedRoll  = GetUnwrappedAngle(camLayer.curveRoll, rot.z);

        AddKey(camLayer.curvePitch, currentFrame, unwrappedPitch);
        AddKey(camLayer.curveYaw, currentFrame, unwrappedYaw);
        AddKey(camLayer.curveRoll, currentFrame, unwrappedRoll);
        
        AddKey(camLayer.curveZoom, currentFrame, projector.perspective);
        AddKey(camLayer.curveFisheye, currentFrame, projector.fisheyePerspective);
    }

    private float GetUnwrappedAngle(AnimationCurve curve, float newAngle)
    {
        if (curve.length == 0) return newAngle;

        float lastVal = curve.Evaluate(currentFrame);
        float delta = newAngle - (lastVal % 360f);
        if (delta > 180f) delta -= 360f;
        else if (delta < -180f) delta += 360f;

        return lastVal + delta;
    }

    void AddKey(AnimationCurve curve, float time, float val) { for (int i = 0; i < curve.keys.Length; i++) { if (Mathf.Approximately(curve.keys[i].time, time)) { curve.RemoveKey(i); break; } } curve.AddKey(time, val); }
    public void ApplyCameraAnimation(float frame)
    {
        CameraLayer camLayer = FindCameraLayer(); if (camLayer == null || camLayer.curveZoom.length == 0) return;
        float p = camLayer.curvePitch.Evaluate(frame); float y = camLayer.curveYaw.Evaluate(frame);
        float r = camLayer.curveRoll.Evaluate(frame); float z = camLayer.curveZoom.Evaluate(frame); float f = camLayer.curveFisheye.Evaluate(frame);
        cam.transform.localEulerAngles = new Vector3(p, y, r); projector.perspective = z; projector.fisheyePerspective = f; painter.SyncCameraFromTransform();
    }

    CameraLayer FindCameraLayer()
    {
        if (activeLayer is CameraLayer cl) return cl;
        return FindHighestVisibleCameraRecursive(root);
    }

    CameraLayer FindHighestVisibleCameraRecursive(LayerNode node)
    {
        if (node is GroupLayer group)
        {
            for (int i = group.children.Count - 1; i >= 0; i--)
            {
                CameraLayer found = FindHighestVisibleCameraRecursive(group.children[i]);
                if (found != null) return found;
            }
        }
        if (node is CameraLayer cam && cam.isVisible) return cam;
        return null;
    }

    public void StepFrame(int dir)
    {
        int next = currentFrame + dir; if (next >= totalFrames) { if (loop) next = 0; else { next = totalFrames - 1; isPlaying = false; } } else if (next < 0) { if (loop) next = totalFrames - 1; else next = 0; }
        currentFrame = next; if (isPlaying || activeLayer is CameraLayer) ApplyCameraAnimation(currentFrame);
        AnimationLayer al = GetActiveAnimationLayer(); if (al != null) AutoSelectLayerForFrame(al); compositionDirty = true;
    }
    public void JumpToKeyframe(int dir)
    {
        AnimationLayer animLayer = GetActiveAnimationLayer();
        if (animLayer != null && animLayer.timelineMap.Count > 1)
        {
            List<int> keys = animLayer.timelineMap.Keys.ToList(); keys.Sort(); int targetFrame = currentFrame;
            if (dir > 0) { int nextKey = -1; foreach (int k in keys) { if (k > currentFrame) { nextKey = k; break; } } if (nextKey != -1) targetFrame = nextKey; else if (loop) targetFrame = keys[0]; }
            else { int prevKey = -1; for (int i = keys.Count - 1; i >= 0; i--) { if (keys[i] < currentFrame) { prevKey = keys[i]; break; } } if (prevKey != -1) targetFrame = prevKey; else if (loop) targetFrame = keys[keys.Count - 1]; }
            currentFrame = targetFrame; AutoSelectLayerForFrame(animLayer); compositionDirty = true; if (activeLayer is CameraLayer) ApplyCameraAnimation(currentFrame); return;
        }
        StepFrame(dir);
    }
    AnimationLayer GetActiveAnimationLayer() { if (activeLayer is AnimationLayer al) return al; if (activeLayer != null && activeLayer.parent is AnimationLayer pl) return pl; return null; }
    void AutoSelectLayerForFrame(AnimationLayer animLayer) { int cellIndex = animLayer.GetActiveCellIndex(currentFrame); if (cellIndex != -1 && cellIndex < animLayer.children.Count) activeLayer = animLayer.children[cellIndex]; }
 
    // --- THE GLOBAL HISTORY ENGINE ---

    public void SaveActiveLayerState()
    {
        if (activeLayer is PaintLayer pl)
        {
            pl.EnsureTextureAllocated();
            if (pl.texture == null) return; 

            foreach (var s in globalRedo) DestroyRT(s.textureSnapshot);
            globalRedo.Clear();

            GlobalHistoryState state = new GlobalHistoryState();
            state.targetLayer = pl;

            if (globalUndo.Count >= maxGlobalHistory)
            {
                GlobalHistoryState oldest = globalUndo[0];
                globalUndo.RemoveAt(0);
                
                state.textureSnapshot = oldest.textureSnapshot; 
                
                if (state.textureSnapshot.width != pl.texture.width || state.textureSnapshot.height != pl.texture.height)
                {
                    DestroyRT(state.textureSnapshot);
                    state.textureSnapshot = SafeAllocator.RequestRenderTexture(pl.texture.descriptor);
                }
            }
            else
            {
                state.textureSnapshot = SafeAllocator.RequestRenderTexture(pl.texture.descriptor);
            }

            if (state.textureSnapshot == null) 
            {
                Debug.LogWarning("Undo state skipped to protect system memory.");
                return; 
            }

            Graphics.CopyTexture(pl.texture, state.textureSnapshot);
            globalUndo.Add(state);
        }
    }

    public void UndoActiveLayer()
    {
        if (globalUndo.Count == 0) return;

        GlobalHistoryState undoState = globalUndo[globalUndo.Count - 1];
        globalUndo.RemoveAt(globalUndo.Count - 1);

        if (undoState.targetLayer == null || undoState.targetLayer.texture == null)
        {
            DestroyRT(undoState.textureSnapshot);
            UndoActiveLayer(); 
            return;
        }

        undoState.targetLayer.EnsureTextureAllocated();

        RenderTexture redoTex = SafeAllocator.RequestRenderTexture(undoState.targetLayer.texture.descriptor);
        
        if (redoTex != null)
        {
            GlobalHistoryState redoState = new GlobalHistoryState();
            redoState.targetLayer = undoState.targetLayer;
            redoState.textureSnapshot = redoTex;
            Graphics.CopyTexture(undoState.targetLayer.texture, redoState.textureSnapshot);
            globalRedo.Add(redoState);
        }
        else
        {
            Debug.LogWarning("Skipping Redo state creation to free up memory for the Undo operation.");
        }

        Graphics.CopyTexture(undoState.textureSnapshot, undoState.targetLayer.texture);
        DestroyRT(undoState.textureSnapshot);

        activeLayer = undoState.targetLayer;
        UpdatePaintTarget(); 
        compositionDirty = true;
    }

    public void RedoActiveLayer()
    {
        if (globalRedo.Count == 0) return;

        GlobalHistoryState redoState = globalRedo[globalRedo.Count - 1];
        globalRedo.RemoveAt(globalRedo.Count - 1);

        if (redoState.targetLayer == null || redoState.targetLayer.texture == null)
        {
            DestroyRT(redoState.textureSnapshot);
            RedoActiveLayer();
            return;
        }

        redoState.targetLayer.EnsureTextureAllocated();

        RenderTexture undoTex = SafeAllocator.RequestRenderTexture(redoState.targetLayer.texture.descriptor);

        if (undoTex != null)
        {
            GlobalHistoryState undoState = new GlobalHistoryState();
            undoState.targetLayer = redoState.targetLayer;
            undoState.textureSnapshot = undoTex;
            Graphics.CopyTexture(redoState.targetLayer.texture, undoState.textureSnapshot);
            globalUndo.Add(undoState);
        }
        else
        {
            Debug.LogWarning("Skipping Undo state creation to force the Redo operation.");
        }

        Graphics.CopyTexture(redoState.textureSnapshot, redoState.targetLayer.texture);
        DestroyRT(redoState.textureSnapshot);

        activeLayer = redoState.targetLayer;
        UpdatePaintTarget();
        compositionDirty = true;
    }

    private void PurgeHistoryRecursive(LayerNode node)
    {
        if (node is PaintLayer pl)
        {
            globalUndo.RemoveAll(s => { if (s.targetLayer == pl) { DestroyRT(s.textureSnapshot); return true; } return false; });
            globalRedo.RemoveAll(s => { if (s.targetLayer == pl) { DestroyRT(s.textureSnapshot); return true; } return false; });
        }
        else if (node is GroupLayer gl)
        {
            foreach (var child in gl.children) PurgeHistoryRecursive(child);
        }
    }

    public int GetUndoHistoryCount()
    {
        return globalUndo.Count;
    }

    public int GetRedoHistoryCount()
    {
        return globalRedo.Count;
    }

    public void ClearOldestUndoState()
    {
        if (globalUndo.Count > 0)
        {
            GlobalHistoryState oldest = globalUndo[0];
            DestroyRT(oldest.textureSnapshot);
            globalUndo.RemoveAt(0);
        }
    }

    public void ClearOldestRedoState()
    {
        if (globalRedo.Count > 0)
        {
            GlobalHistoryState oldest = globalRedo[0];
            DestroyRT(oldest.textureSnapshot);
            globalRedo.RemoveAt(0);
        }
    }
    
    public bool ClearOneHistoryEntry()
    {
        bool freedSomething = false;

        if (globalRedo.Count > 0)
        {
            ClearOldestRedoState();
            freedSomething = true;
        }
        else if (globalUndo.Count > 0)
        {
            ClearOldestUndoState();
            freedSomething = true;
        }

        if (freedSomething)
        {
            System.GC.Collect();
            Resources.UnloadUnusedAssets();
        }

        return freedSomething;
    }
}