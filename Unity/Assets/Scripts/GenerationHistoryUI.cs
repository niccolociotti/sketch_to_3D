using System.Collections;
using System.Collections.Generic;
using Meta.WitAi;
using Meta.WitAi.Configuration;
using Meta.WitAi.Dictation;
using Meta.WitAi.Json;
using Meta.WitAi.Requests;
using Oculus.VoiceSDK.Utilities;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

[DefaultExecutionOrder(-100)]
public sealed class QuestCanvasRay : MonoBehaviour, Oculus.Interaction.ISelector
{
    public event System.Action WhenSelected = delegate { };
    public event System.Action WhenUnselected = delegate { };
    public static bool IsPointingAtUI { get; private set; }
    private Oculus.Interaction.RayInteractor ray;
    private OVRCameraRig rig;
    private LineRenderer beam;
    private Material beamMaterial;
    private bool selected, previousButton;
    private Transform origin;
    private static Oculus.Interaction.ControllerPointerPose[] controllerPointers;
    private static float nextPointerSearch;
    private readonly List<Behaviour> replacedRays = new List<Behaviour>();
    private readonly List<GameObject> replacedVisuals = new List<GameObject>();
    private float nextRaySearch;

    public static bool TryGetControllerPointer(bool right, out Transform pointer)
    {
        pointer = null;
        if (controllerPointers == null || Time.unscaledTime >= nextPointerSearch) {
            controllerPointers = FindObjectsByType<Oculus.Interaction.ControllerPointerPose>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            nextPointerSearch = Time.unscaledTime + 1f;
        }
        foreach (var pose in controllerPointers) {
            if (pose == null || !pose.isActiveAndEnabled || pose.Controller == null || !pose.Controller.IsPoseValid) continue;
            bool isRight = pose.Controller.Handedness == Oculus.Interaction.Input.Handedness.Right;
            if (isRight != right) continue;
            // PokeLocation is the visible white sphere, including the SDK's calibrated offset.
            if (pose.name == "PokeLocation") { pointer = pose.transform; return true; }
            if (pointer == null) pointer = pose.transform;
        }
        return pointer != null;
    }

    private void SuppressDuplicateControllerRays()
    {
        if (Time.unscaledTime < nextRaySearch) return;
        nextRaySearch = Time.unscaledTime + 1f;
        foreach (var existing in FindObjectsByType<Oculus.Interaction.RayInteractor>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)) {
            if (existing == ray || !existing.enabled) continue;
            // Only controller rays; leave hand tracking and near-touch interactions intact.
            if (existing.GetComponentInChildren<Oculus.Interaction.ControllerPointerPose>(true) == null) continue;
            existing.enabled = false;
            if (!replacedRays.Contains(existing)) replacedRays.Add(existing);
            foreach (Transform child in existing.GetComponentsInChildren<Transform>(true)) {
                if ((child.name == "Visuals" || child.name == "RayVisual" || child.name == "RaycasterCursorVisual") && child.gameObject.activeSelf) {
                    replacedVisuals.Add(child.gameObject);
                    child.gameObject.SetActive(false);
                }
            }
        }
    }

    public static void Install(Canvas canvas, FingerTrailTrigger drawing)
    {
        if (canvas == null || canvas.renderMode != RenderMode.WorldSpace) return;
        foreach (var pointable in canvas.GetComponentsInChildren<Oculus.Interaction.PointableCanvas>(true)) {
            var surface = pointable.GetComponentInChildren<Oculus.Interaction.Surfaces.ClippedPlaneSurface>(true);
            if (surface == null || pointable.GetComponent<Oculus.Interaction.RayInteractable>() != null) continue;
            var interactable = pointable.gameObject.AddComponent<Oculus.Interaction.RayInteractable>();
            interactable.InjectAllRayInteractable(surface);
            interactable.InjectOptionalPointableElement(pointable);
        }
        var pointer = canvas.GetComponent<QuestCanvasRay>();
        if (pointer == null) pointer = canvas.gameObject.AddComponent<QuestCanvasRay>();
    }

    private void Update()
    {
        if (rig == null) rig = FindFirstObjectByType<OVRCameraRig>();
        if (rig == null) return;
        Transform anchor = TryGetControllerPointer(true, out Transform pointer) ? pointer : rig.rightControllerAnchor;
        if (anchor == null) return;
        if (ray == null) {
            var rayObject = new GameObject("UIControllerRay");
            rayObject.transform.SetParent(transform, false);
            rayObject.SetActive(false);
            ray = rayObject.AddComponent<Oculus.Interaction.RayInteractor>();
            ray.InjectAllRayInteractor(this, anchor);
            ray.MaxRayLength = 5f;
            beam = rayObject.AddComponent<LineRenderer>();
            beam.useWorldSpace = true;
            beam.positionCount = 2;
            beam.startWidth = beam.endWidth = 0.0015f;
            Shader shader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Color");
            if (shader != null) {
                beamMaterial = new Material(shader);
                beamMaterial.color = Color.cyan;
                beam.sharedMaterial = beamMaterial;
            }
            beam.enabled = false;
            rayObject.SetActive(true);
        }
        SuppressDuplicateControllerRays();
        if (origin != anchor) {
            if (selected) { WhenUnselected(); selected = false; }
            origin = anchor;
            ray.InjectRayOrigin(anchor);
        }
        bool held = OVRInput.Get(OVRInput.RawButton.A);
        if (held && !previousButton && ray.CollisionInfo.HasValue && !GenerationHistoryUI.BothGripsPressed) {
            selected = true;
            WhenSelected();
        }
        if (!held && selected) { WhenUnselected(); selected = false; }
        previousButton = held;
    }

    private void LateUpdate()
    {
        IsPointingAtUI = ray != null && (ray.CollisionInfo.HasValue || selected);
        if (beam == null) return;
        beam.enabled = IsPointingAtUI && origin != null;
        if (beam.enabled) { beam.SetPosition(0, ray.Origin); beam.SetPosition(1, ray.End); }
    }

    private void OnDisable()
    {
        if (selected) WhenUnselected();
        selected = previousButton = false;
        IsPointingAtUI = false;
        if (beam != null) beam.enabled = false;
    }
    private void OnDestroy() {
        foreach (var existing in replacedRays) if (existing != null) existing.enabled = true;
        foreach (var visual in replacedVisuals) if (visual != null) visual.SetActive(true);
        controllerPointers = null;
        if (beamMaterial != null) Destroy(beamMaterial);
    }
}

public class GenerationHistoryUI : MonoBehaviour
{
    public static bool IsImageEditing { get; private set; }
    public static bool IsSpatialMeshMode { get; private set; }
    private GameObject spatialMeshPage;
    private GameObject spatialTexturePage;
    private GameObject spatialToolsPage;
    private Button toolsPageTab, freehandToolButton, straightToolButton;
    private Toggle generationSnapToggle, spatialSnapToggle;
    private readonly Dictionary<FingerTrailTrigger.DrawingTool, Button> shapeToolButtons = new Dictionary<FingerTrailTrigger.DrawingTool, Button>();
    private GameObject spatialTabs;
    private GameObject spatialFeedback;
    private Button meshPageTab, texturePageTab;
    private GameObject modeSelectionPage;
    private GameObject modeTabs;
    private Button changeModeButton;
    public static bool IsSelectingMode { get; private set; }
    private Button spatialMeshTab;
    private SpatialSketchMeshClient spatialMeshClient;
    public static bool IsPlanarSketching { get; private set; }
    private GameObject planarPage;
    private Button planarTabButton;
    private PlanarSketchCanvas planarSketch;
    private TMP_InputField planarPrompt;
    public static bool BothGripsPressed =>
        OVRInput.Get(OVRInput.RawAxis1D.LHandTrigger) > 0.65f &&
        OVRInput.Get(OVRInput.RawAxis1D.RHandTrigger) > 0.65f;
    private OVRCameraRig moveRig;
    private bool movingPanel;
    private Vector3 grabMidpoint;
    private Vector3 grabPanelPosition;
    private Quaternion grabPanelRotation, grabHandsRotation;
    private CanvasGroup moveCanvasGroup;
    private bool previousBlocksRaycasts;

    private void StopMovingPanel()
    {
        if (movingPanel && moveCanvasGroup != null)
            moveCanvasGroup.blocksRaycasts = previousBlocksRaycasts;
        movingPanel = false;
    }

    private void LateUpdate()
    {
        if (SpatialSketchMeshClient.IsManipulatingMesh || !BothGripsPressed || targetCanvas == null ||
            targetCanvas.renderMode != RenderMode.WorldSpace || rootPanel == null ||
            !rootPanel.activeInHierarchy)
        {
            StopMovingPanel();
            return;
        }
        if (moveRig == null) moveRig = FindObjectOfType<OVRCameraRig>();
        if (moveRig == null || moveRig.leftHandAnchor == null || moveRig.rightHandAnchor == null ||
            !OVRInput.IsControllerConnected(OVRInput.Controller.LTouch) ||
            !OVRInput.IsControllerConnected(OVRInput.Controller.RTouch) ||
            !OVRInput.GetControllerPositionTracked(OVRInput.Controller.LTouch) ||
            !OVRInput.GetControllerPositionTracked(OVRInput.Controller.RTouch))
        {
            StopMovingPanel();
            return;
        }
        Transform left = moveRig.leftControllerAnchor != null ? moveRig.leftControllerAnchor : moveRig.leftHandAnchor;
        Transform right = moveRig.rightControllerAnchor != null ? moveRig.rightControllerAnchor : moveRig.rightHandAnchor;
        Vector3 midpoint = (left.position + right.position) * 0.5f;
        Vector3 axis = right.position - left.position;
        axis.y = 0f;
        if (axis.sqrMagnitude < 0.0025f) { StopMovingPanel(); return; }
        Quaternion handsRotation = Quaternion.LookRotation(axis.normalized, Vector3.up);
        if (!movingPanel)
        {
            grabMidpoint = midpoint;
            grabPanelPosition = targetCanvas.transform.position;
            Vector3 forward = Vector3.ProjectOnPlane(targetCanvas.transform.forward, Vector3.up);
            if (forward.sqrMagnitude < 0.001f) forward = Vector3.forward;
            grabPanelRotation = Quaternion.LookRotation(forward.normalized, Vector3.up);
            grabHandsRotation = handsRotation;
            moveCanvasGroup = rootPanel.GetComponent<CanvasGroup>();
            if (moveCanvasGroup == null) moveCanvasGroup = rootPanel.AddComponent<CanvasGroup>();
            previousBlocksRaycasts = moveCanvasGroup.blocksRaycasts;
            moveCanvasGroup.blocksRaycasts = false;
            if (imageEditor != null) imageEditor.EndStroke();
            movingPanel = true;
        }
        Quaternion delta = handsRotation * Quaternion.Inverse(grabHandsRotation);
        targetCanvas.transform.SetPositionAndRotation(midpoint + delta * (grabPanelPosition - grabMidpoint),
            delta * grabPanelRotation);
    }
    private GameObject editingPage;
    private GeneratedImageEditor imageEditor;
    private Button editingTabButton;
    private TMP_InputField editPrompt;
    private bool dictatingEdit;
    [Header("References")]
    public FlaskSenderOnly flaskSender;
    public Canvas targetCanvas;
    public FingerTrailTrigger fingerTrailTrigger;
    public MonoBehaviour dictationExperience;
    public DictationService dictationService;
    public DictationPromptController dictationPromptController;

    [Header("History")]
    public int maxHistory = 4;

    [Header("Layout")]
    public Vector2 panelSize = new Vector2(390f, 820f);
    public Vector2 panelPosition = Vector2.zero;
    public float worldCanvasPanelScale = 0.04f;

    [Header("Legacy UI")]
    public bool hideLegacyControls = true;

    [Header("Trellis Scene")]
    public string trellisSceneName = "TrellisGenerationScene";

    private readonly List<GeneratedImageResult> history = new List<GeneratedImageResult>();
    private readonly List<HistorySlot> historySlots = new List<HistorySlot>();

    private GameObject rootPanel;
    private GameObject parametersPage;
    private GameObject previewPage;
    private RawImage latestPreview;
    private TMP_InputField generationPrompt;
    private RuntimePromptKeyboard promptKeyboard;
    private TextMeshProUGUI latestInfoText;
    private TextMeshProUGUI statusText;
    private Button generate3DButton;
    private Button parametersTabButton;
    private Button previewTabButton;
    private Button microphoneButton;
    private Button handednessButton;
    private GeneratedImageResult selectedResult;
    private bool dictationEventsWired;
    private bool dictationPromptControllerWired;
    private bool receivedTranscription;
    private bool reachedVoiceThreshold;
    private bool waitingForMicPermission;
    private float maxMicLevelDuringRequest;
    private float lastMicLevelStatusTime;

    private readonly Color panelColor = new Color(0.08f, 0.09f, 0.1f, 0.92f);
    private readonly Color surfaceColor = new Color(0.15f, 0.16f, 0.18f, 0.96f);
    private readonly Color selectedColor = new Color(0.1f, 0.55f, 0.95f, 1f);
    private readonly Color idleColor = new Color(0.28f, 0.29f, 0.31f, 1f);

    private void Awake()
    {
        if (flaskSender == null)
        {
            flaskSender = GetComponent<FlaskSenderOnly>();
        }

        ResolveSceneReferences();
    }

    private void OnEnable()
    {
        ResolveSceneReferences();
        WireDictationPromptController();

        if (flaskSender != null)
        {
            flaskSender.GenerationStarted += HandleGenerationStarted;
            flaskSender.GenerationCompleted += HandleGenerationCompleted;
            flaskSender.GenerationFailed += HandleGenerationFailed;
        }
    }

    private void OnDisable()
    {
        StopMovingPanel();
        IsImageEditing = false;
        IsSpatialMeshMode = false;
        IsSelectingMode = false;
        IsPlanarSketching = false;
        if (flaskSender != null)
        {
            flaskSender.GenerationStarted -= HandleGenerationStarted;
            flaskSender.GenerationCompleted -= HandleGenerationCompleted;
            flaskSender.GenerationFailed -= HandleGenerationFailed;
        }

        UnwireDictationEvents();
        UnwireDictationPromptController();
    }

    private void Start()
    {
        ResolveCanvas();
        HideLegacyControls();
        BuildUI();
        QuestCanvasRay.Install(targetCanvas, fingerTrailTrigger);
        var restored = GenerationHistorySession.Restore(SceneManager.GetActiveScene().path, history);
        if (restored != null) SelectResult(restored);
        ShowPage(restored != null ? previewPage : modeSelectionPage);
        UpdateHistoryUI();
    }

    private void Update()
    {
        RefreshPromptText();
        if (fingerTrailTrigger != null) {
            if (generationSnapToggle != null) generationSnapToggle.SetIsOnWithoutNotify(fingerTrailTrigger.SnapEnabled);
            if (spatialSnapToggle != null) spatialSnapToggle.SetIsOnWithoutNotify(fingerTrailTrigger.SnapEnabled);
        }
        if (spatialToolsPage != null && spatialToolsPage.activeSelf && fingerTrailTrigger != null)
        {
            SetButtonColor(freehandToolButton, fingerTrailTrigger.ActiveTool == FingerTrailTrigger.DrawingTool.Libero ? selectedColor : idleColor);
            SetButtonColor(straightToolButton, fingerTrailTrigger.IsStraightLineMode ? selectedColor : idleColor);
            foreach (var entry in shapeToolButtons)
                SetButtonColor(entry.Value, fingerTrailTrigger.ActiveTool == entry.Key ? selectedColor : idleColor);
        }
    }

    private void ResolveCanvas()
    {
        if (targetCanvas != null)
        {
            return;
        }

#pragma warning disable CS0618
        Canvas[] canvases = FindObjectsOfType<Canvas>(true);
#pragma warning restore CS0618
        foreach (Canvas canvas in canvases)
        {
            if (canvas.renderMode == RenderMode.WorldSpace)
            {
                targetCanvas = canvas;
                return;
            }
        }

        if (canvases.Length > 0)
        {
            targetCanvas = canvases[0];
            return;
        }

        GameObject canvasObject = new GameObject("GeneratedRuntimeCanvas", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
        targetCanvas = canvasObject.GetComponent<Canvas>();
        targetCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
    }

    private void ResolveSceneReferences()
    {
        if (fingerTrailTrigger == null)
        {
#pragma warning disable CS0618
            fingerTrailTrigger = FindObjectOfType<FingerTrailTrigger>(true);
#pragma warning restore CS0618
        }

        if (dictationExperience == null)
        {
#pragma warning disable CS0618
            MonoBehaviour[] behaviours = FindObjectsOfType<MonoBehaviour>(true);
#pragma warning restore CS0618
            foreach (MonoBehaviour behaviour in behaviours)
            {
                if (behaviour != null && behaviour.GetType().FullName == "Oculus.Voice.Dictation.AppDictationExperience")
                {
                    dictationExperience = behaviour;
                    break;
                }
            }
        }

        if (dictationService == null)
        {
#pragma warning disable CS0618
            dictationService = FindObjectOfType<DictationService>(true);
#pragma warning restore CS0618
        }

        if (dictationPromptController == null)
        {
#pragma warning disable CS0618
            dictationPromptController = FindObjectOfType<DictationPromptController>(true);
#pragma warning restore CS0618
        }

        if (dictationPromptController == null && dictationService != null)
        {
            dictationPromptController = dictationService.GetComponent<DictationPromptController>();
            if (dictationPromptController == null)
            {
                dictationPromptController = dictationService.gameObject.AddComponent<DictationPromptController>();
            }
        }

        if (dictationPromptController != null)
        {
            if (dictationPromptController.flaskSender == null)
            {
                dictationPromptController.flaskSender = flaskSender;
            }

            if (dictationPromptController.dictationService == null)
            {
                dictationPromptController.dictationService = dictationService;
            }
        }

        WireDictationPromptController();
    }

    private void WireDictationPromptController()
    {
        if (dictationPromptControllerWired || dictationPromptController == null)
        {
            return;
        }

        dictationPromptController.StatusChanged += HandleDictationControllerStatus;
        dictationPromptController.PromptChanged += HandleDictationControllerPrompt;
        dictationPromptControllerWired = true;
    }

    private void UnwireDictationPromptController()
    {
        if (!dictationPromptControllerWired || dictationPromptController == null)
        {
            return;
        }

        dictationPromptController.StatusChanged -= HandleDictationControllerStatus;
        dictationPromptController.PromptChanged -= HandleDictationControllerPrompt;
        dictationPromptControllerWired = false;
    }

    private void HandleDictationControllerStatus(string message)
    {
        SetStatus(message);
    }

    private void HandleDictationControllerPrompt(string text)
    {
        if (dictatingEdit) { ApplyTranscription(text); return; }
        RefreshPromptText();
    }

    private void WireDictationEvents()
    {
        if (dictationEventsWired || dictationService == null)
        {
            return;
        }

        dictationService.DictationEvents.OnStartListening.AddListener(HandleDictationStarted);
        dictationService.DictationEvents.OnStoppedListening.AddListener(HandleDictationStopped);
        dictationService.DictationEvents.OnStoppedListeningDueToInactivity.AddListener(HandleDictationStoppedDueToInactivity);
        dictationService.DictationEvents.OnStoppedListeningDueToTimeout.AddListener(HandleDictationStoppedDueToTimeout);
        dictationService.DictationEvents.OnMinimumWakeThresholdHit.AddListener(HandleWakeThresholdHit);
        dictationService.DictationEvents.OnMicLevelChanged.AddListener(HandleMicLevelChanged);
        dictationService.DictationEvents.OnPartialTranscription.AddListener(HandlePartialTranscription);
        dictationService.DictationEvents.OnFullTranscription.AddListener(HandleFullTranscription);
        dictationService.DictationEvents.OnUserPartialTranscription.AddListener(HandleUserPartialTranscription);
        dictationService.DictationEvents.OnUserFullTranscription.AddListener(HandleUserFullTranscription);
        dictationService.DictationEvents.OnError.AddListener(HandleDictationError);
        dictationService.DictationEvents.OnComplete.AddListener(HandleDictationComplete);
        dictationEventsWired = true;
    }

    private void UnwireDictationEvents()
    {
        if (!dictationEventsWired || dictationService == null)
        {
            return;
        }

        dictationService.DictationEvents.OnStartListening.RemoveListener(HandleDictationStarted);
        dictationService.DictationEvents.OnStoppedListening.RemoveListener(HandleDictationStopped);
        dictationService.DictationEvents.OnStoppedListeningDueToInactivity.RemoveListener(HandleDictationStoppedDueToInactivity);
        dictationService.DictationEvents.OnStoppedListeningDueToTimeout.RemoveListener(HandleDictationStoppedDueToTimeout);
        dictationService.DictationEvents.OnMinimumWakeThresholdHit.RemoveListener(HandleWakeThresholdHit);
        dictationService.DictationEvents.OnMicLevelChanged.RemoveListener(HandleMicLevelChanged);
        dictationService.DictationEvents.OnPartialTranscription.RemoveListener(HandlePartialTranscription);
        dictationService.DictationEvents.OnFullTranscription.RemoveListener(HandleFullTranscription);
        dictationService.DictationEvents.OnUserPartialTranscription.RemoveListener(HandleUserPartialTranscription);
        dictationService.DictationEvents.OnUserFullTranscription.RemoveListener(HandleUserFullTranscription);
        dictationService.DictationEvents.OnError.RemoveListener(HandleDictationError);
        dictationService.DictationEvents.OnComplete.RemoveListener(HandleDictationComplete);
        dictationEventsWired = false;
    }

    private void HideLegacyControls()
    {
        if (!hideLegacyControls)
        {
            return;
        }

        DisableObjectByName("PokeMano");
        DisableObjectByName("PokePrompt");
        DisableObjectByName("StrenghtSlider");
        DisableObjectByName("EndPercentSlider");
        DisableObjectByName("CFGSlider");
        DisableObjectByName("StepsSlider");
    }

    private void DisableObjectByName(string objectName)
    {
        Transform[] allTransforms = Resources.FindObjectsOfTypeAll<Transform>();
        foreach (Transform candidate in allTransforms)
        {
            if (candidate == null || candidate.name != objectName)
            {
                continue;
            }

            if (!candidate.gameObject.scene.IsValid())
            {
                continue;
            }

            candidate.gameObject.SetActive(false);
        }
    }

    private void BuildUI()
    {
        if (rootPanel != null || targetCanvas == null)
        {
            return;
        }

        rootPanel = CreateRect("AI_Generation_UI", targetCanvas.transform, panelSize);
        promptKeyboard = rootPanel.AddComponent<RuntimePromptKeyboard>();
        RectTransform rootRect = rootPanel.GetComponent<RectTransform>();
        rootRect.anchorMin = new Vector2(0.5f, 0.5f);
        rootRect.anchorMax = new Vector2(0.5f, 0.5f);
        rootRect.pivot = new Vector2(0.5f, 0.5f);
        rootRect.anchoredPosition = panelPosition;
        if (targetCanvas.renderMode == RenderMode.WorldSpace)
        {
            rootRect.localScale = Vector3.one * worldCanvasPanelScale;
        }
        AddImage(rootPanel, panelColor, false);

        VerticalLayoutGroup rootLayout = rootPanel.AddComponent<VerticalLayoutGroup>();
        rootLayout.padding = new RectOffset(14, 14, 14, 14);
        rootLayout.spacing = 10;
        rootLayout.childControlWidth = true;
        rootLayout.childControlHeight = false;
        rootLayout.childForceExpandWidth = true;
        rootLayout.childForceExpandHeight = false;

        AddText("Title", rootPanel.transform, "Generazione AI", 24, FontStyles.Bold, TextAlignmentOptions.Center, 34);

        GameObject tabs = CreateRect("Tabs", rootPanel.transform, new Vector2(0, 42));
        modeTabs = tabs;
        HorizontalLayoutGroup tabsLayout = tabs.AddComponent<HorizontalLayoutGroup>();
        tabsLayout.spacing = 8;
        tabsLayout.childControlWidth = true;
        tabsLayout.childControlHeight = true;
        tabsLayout.childForceExpandWidth = true;
        tabsLayout.childForceExpandHeight = true;

        parametersTabButton = CreateButton("ParametriTab", tabs.transform, "Parametri", () => ShowPage(parametersPage));
        previewTabButton = CreateButton("PreviewTab", tabs.transform, "Preview", () => ShowPage(previewPage));
        editingTabButton = CreateButton("EditingTab", tabs.transform, "Modifica", () => ShowPage(editingPage));
        planarTabButton = CreateButton("Sketch2DTab", tabs.transform, "Sketch 2D", () => ShowPage(planarPage));
        spatialMeshTab = CreateButton("Mesh3DTab", tabs.transform, "Mesh 3D", () => ShowPage(spatialMeshPage));
        foreach (var label in tabs.GetComponentsInChildren<TextMeshProUGUI>())
        {
            label.enableAutoSizing = true;
            label.fontSizeMin = 9;
            label.fontSizeMax = 15;
        }

        statusText = AddText("StatusText", rootPanel.transform, "Pronto.", 13, FontStyles.Normal, TextAlignmentOptions.Left, 42);
        spatialTabs = CreateRect("SpatialTabs", rootPanel.transform, new Vector2(0, 42));
        var spatialTabsLayout = spatialTabs.AddComponent<HorizontalLayoutGroup>();
        spatialTabsLayout.spacing = 8;
        spatialTabsLayout.childControlWidth = spatialTabsLayout.childControlHeight = true;
        spatialTabsLayout.childForceExpandWidth = spatialTabsLayout.childForceExpandHeight = true;
        meshPageTab = CreateButton("MeshTab", spatialTabs.transform, "Mesh", () => ShowPage(spatialMeshPage));
        texturePageTab = CreateButton("TextureTab", spatialTabs.transform, "Texture", () => ShowPage(spatialTexturePage));
        toolsPageTab = CreateButton("ToolsTab", spatialTabs.transform, "Strumenti", () => ShowPage(spatialToolsPage));
        changeModeButton = CreateButton("ChangeMode", rootPanel.transform, "Cambia modalità", () => ShowPage(modeSelectionPage));

        modeSelectionPage = CreatePage("ModeSelectionPage");
        parametersPage = CreatePage("ParametersPage");
        previewPage = CreatePage("PreviewPage");
        editingPage = CreatePage("EditingPage");
        planarPage = CreatePage("Sketch2DPage");
        spatialMeshPage = CreatePage("SpatialMeshPage");
        spatialTexturePage = CreatePage("SpatialTexturePage");
        spatialToolsPage = CreatePage("SpatialToolsPage");

        BuildModeSelectionPage();
        BuildParametersPage();
        BuildPreviewPage();
        BuildEditingPage();
        BuildPlanarPage();
        BuildSpatialMeshPage();
        BuildSpatialToolsPage();
    }

    private void BuildModeSelectionPage()
    {
        AddText("ModeSelectionTitle", modeSelectionPage.transform, "Come vuoi creare?",
            24, FontStyles.Bold, TextAlignmentOptions.Center, 60);
        Button generate = CreateButton("SelectGenerationPipeline", modeSelectionPage.transform,
            "Genera modello 3D", () => ShowPage(parametersPage));
        ((RectTransform)generate.transform).SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, 72);
        AddText("GenerationPipelineDescription", modeSelectionPage.transform,
            "Pipeline di generazione: sketch → immagine → modello 3D.",
            16, FontStyles.Normal, TextAlignmentOptions.Center, 70);
        Button create = CreateButton("SelectMeshTexture", modeSelectionPage.transform,
            "Crea modello 3D", () => ShowPage(spatialMeshPage));
        ((RectTransform)create.transform).SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, 72);
        AddText("MeshTextureDescription", modeSelectionPage.transform,
            "Disegna nello spazio, genera la mesh e applica la texture.",
            16, FontStyles.Normal, TextAlignmentOptions.Center, 70);
    }

    private void BuildSpatialToolsPage()
    {
        AddText("SpatialToolsTitle", spatialToolsPage.transform, "Strumenti di disegno",
            20, FontStyles.Bold, TextAlignmentOptions.Left, 34);
        AddText("SpatialToolsHint", spatialToolsPage.transform,
            "Forme: trigger e trascina per dimensionare; ruota per orientare. Con le guide, l'allineamento è automatico. Rilascia il trigger per confermare.",
            14, FontStyles.Normal, TextAlignmentOptions.Left, 58);
        freehandToolButton = CreateButton("FreehandTool", spatialToolsPage.transform, "Libero", () => {
            if (fingerTrailTrigger != null) fingerTrailTrigger.SetStraightLineMode(false);
        });
        straightToolButton = CreateButton("StraightTool", spatialToolsPage.transform, "Retta", () => {
            if (fingerTrailTrigger != null) fingerTrailTrigger.SetStraightLineMode(true);
        });
        freehandToolButton.interactable = straightToolButton.interactable = fingerTrailTrigger != null;
        AddText("ShapesLabel", spatialToolsPage.transform, "Forme geometriche",
            16, FontStyles.Bold, TextAlignmentOptions.Left, 26);
        GameObject shapes = CreateRect("ShapeTools", spatialToolsPage.transform, new Vector2(0, 88));
        var shapeGrid = shapes.AddComponent<GridLayoutGroup>();
        shapeGrid.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
        shapeGrid.constraintCount = 2;
        shapeGrid.cellSize = new Vector2((panelSize.x - 36f) / 2f, 40f);
        shapeGrid.spacing = new Vector2(8, 8);
        foreach (var tool in new[] { FingerTrailTrigger.DrawingTool.Quadrato, FingerTrailTrigger.DrawingTool.Rettangolo,
            FingerTrailTrigger.DrawingTool.Cerchio, FingerTrailTrigger.DrawingTool.Ellisse }) {
            var selectedTool = tool;
            Button button = CreateButton("Shape" + tool, shapes.transform, tool.ToString(), () => {
                if (fingerTrailTrigger != null) fingerTrailTrigger.SetTool(selectedTool);
            });
            button.interactable = fingerTrailTrigger != null;
            shapeToolButtons.Add(tool, button);
        }
        Toggle snap = CreateToggle("AutomaticSnap", spatialToolsPage.transform, "Snap automatico", fingerTrailTrigger != null && fingerTrailTrigger.SnapEnabled);
        spatialSnapToggle = snap;
        snap.interactable = fingerTrailTrigger != null;
        snap.onValueChanged.AddListener(enabled => { if (fingerTrailTrigger != null) fingerTrailTrigger.SnapEnabled = enabled; });
        Toggle guides = CreateToggle("AlignmentGuides", spatialToolsPage.transform, "Guide di allineamento 3D", false);
        guides.interactable = fingerTrailTrigger != null;
        Button plane = null;
        plane = CreateButton("GuidePlane", spatialToolsPage.transform, "Orientamento figure: frontale", () => {
            if (fingerTrailTrigger == null) return;
            fingerTrailTrigger.CycleAlignmentPlane();
            var selected = fingerTrailTrigger.AlignmentPlane;
            plane.GetComponentInChildren<TextMeshProUGUI>().text = "Orientamento figure: " +
                (selected == FingerTrailTrigger.GuidePlane.XZ ? "orizzontale" :
                 selected == FingerTrailTrigger.GuidePlane.YZ ? "laterale" : "frontale");
        });
        plane.interactable = false;
        guides.onValueChanged.AddListener(enabled => {
            if (fingerTrailTrigger != null) fingerTrailTrigger.SetAlignmentGuides(enabled);
            plane.interactable = enabled && fingerTrailTrigger != null;
        });
        var toolsInteraction = CreateButton("ToolsMeshInteraction", spatialToolsPage.transform,
            "Manipola mesh", spatialMeshClient.ToggleMeshInteraction);
        spatialMeshClient.toolsInteractionLabel = toolsInteraction.GetComponentInChildren<TextMeshProUGUI>();
        CreateButton("ToolsClearSketch", spatialToolsPage.transform, "Pulisci sketch", () => {
            if (!SpatialSketchMeshClient.IsGenerating && fingerTrailTrigger != null) fingerTrailTrigger.ClearDrawing();
        });
    }

    private void BuildSpatialMeshPage()
    {
        AddText("SpatialMeshHint", spatialMeshPage.transform,
            "Disegna i contorni dell'oggetto nello spazio e premi Genera mesh. NeuralSketch2Surf usa le coordinate 3D dei tratti.",
            14, FontStyles.Normal, TextAlignmentOptions.Left, 80);
        spatialMeshClient = gameObject.AddComponent<SpatialSketchMeshClient>();
        spatialMeshClient.server = flaskSender;
        spatialMeshClient.drawing = fingerTrailTrigger;
        spatialMeshClient.panel = rootPanel.transform;
        CreateSliderRow("Threshold", spatialMeshPage.transform, 0.05f, 0.95f, 0.6f, false, 0.05f,
            value => spatialMeshClient.threshold = value);
        CreateSliderRow("Margin", spatialMeshPage.transform, 1.05f, 2f, 1.2f, false, 0.05f,
            value => spatialMeshClient.margin = value);
        CreateButton("GenerateSpatialMesh", spatialMeshPage.transform, "Genera mesh", spatialMeshClient.Generate);
        CreateSliderRow("Fidelity (0 = liscia, 1 = fedele)", spatialMeshPage.transform, 0f, 1f, 0.4f, false, 0.05f,
            value => spatialMeshClient.fidelity = value);
        CreateButton("SmoothSpatialMesh", spatialMeshPage.transform, "Applica smoothing", spatialMeshClient.ApplySmoothing);
        var interactionButton = CreateButton("SpatialMeshInteraction", spatialMeshPage.transform, "Manipola mesh", spatialMeshClient.ToggleMeshInteraction);
        spatialMeshClient.interactionLabel = interactionButton.GetComponentInChildren<TextMeshProUGUI>();
        CreateButton("ClearSpatialDrawing", spatialMeshPage.transform, "Pulisci sketch", () => {
            if (!SpatialSketchMeshClient.IsGenerating && fingerTrailTrigger != null) fingerTrailTrigger.ClearDrawing();
        });
        AddText("SpatialTextureHint", spatialTexturePage.transform,
            "Genera prima la mesh nella scheda Mesh. Poi crea un'immagine di riferimento e applica la texture.",
            14, FontStyles.Normal, TextAlignmentOptions.Left, 50);
        spatialMeshClient.texturePrompt = CreatePromptField("SpatialTexturePrompt", spatialTexturePage.transform,
            "Descrivi colori e materiali dell'oggetto...");
        Toggle scribbleToggle = CreateToggle("TextureControlNetScribble", spatialTexturePage.transform,
            "ControlNet Scribble", spatialMeshClient.useControlNetScribble);
        spatialMeshClient.generateTextureImageButton = CreateButton("GenerateTextureReference", spatialTexturePage.transform,
            "Genera / rigenera immagine", spatialMeshClient.GenerateTextureImage);
        spatialMeshClient.generateTextureImageButton.interactable = false;
        GameObject referenceFrame = CreateRect("TextureReferenceFrame", spatialTexturePage.transform, new Vector2(0, 196));
        var previews = referenceFrame.AddComponent<HorizontalLayoutGroup>();
        previews.spacing = 8;
        previews.childControlWidth = true;
        previews.childControlHeight = true;
        previews.childForceExpandWidth = true;
        previews.childForceExpandHeight = true;
        GameObject frontColumn = CreateRect("FrontRenderColumn", referenceFrame.transform, Vector2.zero);
        GameObject referenceColumn = CreateRect("ReferenceColumn", referenceFrame.transform, Vector2.zero);
        foreach (GameObject column in new[] { frontColumn, referenceColumn }) {
            var layout = column.AddComponent<VerticalLayoutGroup>();
            layout.spacing = 8;
            layout.childControlWidth = false;
            layout.childControlHeight = false;
            layout.childForceExpandWidth = false;
            layout.childForceExpandHeight = false;
            layout.childAlignment = TextAnchor.UpperCenter;
        }
        var frontLabel = AddText("FrontRenderLabel", frontColumn.transform, "Sketch a 3/4", 14, FontStyles.Bold, TextAlignmentOptions.Center, 28);
        frontLabel.rectTransform.sizeDelta = new Vector2(170, 28);
        var referenceLabel = AddText("ReferenceLabel", referenceColumn.transform, "Riferimento texture", 14, FontStyles.Bold, TextAlignmentOptions.Center, 28);
        referenceLabel.rectTransform.sizeDelta = new Vector2(170, 28);
        spatialMeshClient.frontRenderImage = CreateRawImage("MeshFrontRender", frontColumn.transform, new Vector2(160, 160));
        spatialMeshClient.frontRenderImage.color = Color.clear;
        RawImage reference = CreateRawImage("TextureReferenceImage", referenceColumn.transform, new Vector2(160, 160));
        reference.rectTransform.anchorMin = reference.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
        reference.raycastTarget = false; reference.color = Color.clear;
        spatialMeshClient.textureImage = reference;
        GameObject sketchControls = CreateRect("SketchControls", spatialTexturePage.transform, new Vector2(0, 58));
        var sketchControlsLayout = sketchControls.AddComponent<HorizontalLayoutGroup>();
        sketchControlsLayout.spacing = 8;
        sketchControlsLayout.childControlWidth = true;
        sketchControlsLayout.childControlHeight = false;
        sketchControlsLayout.childForceExpandWidth = true;
        sketchControlsLayout.childForceExpandHeight = false;
        CreateSliderRow("Sensibilità bordi", sketchControls.transform, 0f, 1f, spatialMeshClient.sketchSensitivity,
            false, 0.05f, spatialMeshClient.SetSketchSensitivity);
        CreateSliderRow("Spessore linee (px)", sketchControls.transform, 3f, 6f, spatialMeshClient.sketchThickness,
            true, 1f, spatialMeshClient.SetSketchThickness);
        UnityEngine.Events.UnityAction<bool> updateReferenceLayout = enabled => {
            spatialMeshClient.useControlNetScribble = enabled;
            frontColumn.SetActive(enabled);
            sketchControls.SetActive(enabled);
            ((RectTransform)referenceFrame.transform).SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, enabled ? 196f : 256f);
            spatialMeshClient.SetReferencePreviewSize(enabled ? 160f : 220f);
            LayoutRebuilder.MarkLayoutForRebuild((RectTransform)spatialTexturePage.transform);
        };
        scribbleToggle.onValueChanged.AddListener(updateReferenceLayout);
        updateReferenceLayout(scribbleToggle.isOn);
        spatialMeshClient.applyTextureButton = CreateButton("ApplySpatialTexture", spatialTexturePage.transform,
            "Applica texture", spatialMeshClient.ApplyTexture);
        spatialMeshClient.applyTextureButton.interactable = false;
        var textureInteraction = CreateButton("TextureMeshInteraction", spatialTexturePage.transform,
            "Manipola mesh", spatialMeshClient.ToggleMeshInteraction);
        spatialMeshClient.textureInteractionLabel = textureInteraction.GetComponentInChildren<TextMeshProUGUI>();
        spatialFeedback = CreateRect("SpatialFeedback", rootPanel.transform, new Vector2(0, 120));
        var feedbackLayout = spatialFeedback.AddComponent<VerticalLayoutGroup>();
        feedbackLayout.spacing = 10;
        feedbackLayout.childControlWidth = true;
        feedbackLayout.childControlHeight = false;
        feedbackLayout.childForceExpandWidth = true;
        feedbackLayout.childForceExpandHeight = false;
        spatialMeshClient.status = AddText("SpatialMeshStatus", spatialFeedback.transform, "Pronto. Disegna nello spazio.",
            14, FontStyles.Normal, TextAlignmentOptions.Left, 60);
        GameObject track = CreateRect("SpatialProgressTrack", spatialFeedback.transform, new Vector2(0, 18));
        AddImage(track, new Color(0.18f, 0.2f, 0.24f, 1), false);
        GameObject fill = CreateRect("SpatialProgressFill", track.transform, Vector2.zero);
        spatialMeshClient.progressFill = (RectTransform)fill.transform;
        spatialMeshClient.progressFill.anchorMin = Vector2.zero;
        spatialMeshClient.progressFill.anchorMax = new Vector2(0, 1);
        spatialMeshClient.progressFill.offsetMin = spatialMeshClient.progressFill.offsetMax = Vector2.zero;
        spatialMeshClient.progressImage = AddImage(fill, new Color(0.1f, 0.55f, 0.95f, 1), false);
        spatialMeshClient.progressLabel = AddText("SpatialProgressLabel", spatialFeedback.transform, "Pronto",
            14, FontStyles.Normal, TextAlignmentOptions.Left, 22);
    }

    private void BuildPlanarPage()
    {
        AddText("Sketch2DHint", planarPage.transform,
            "Penna e gomma: tieni premuto il grilletto puntando il foglio. Il tocco non disegna. Entrambi i grip: sposta e ruota il pannello.",
            13, FontStyles.Normal, TextAlignmentOptions.Left, 50);
        GameObject frame = CreateRect("Sketch2DFrame", planarPage.transform, new Vector2(0, 340));
        RawImage paper = CreateRawImage("Sketch2DPaper", frame.transform, new Vector2(340, 340));
        paper.raycastTarget = true;
        planarSketch = paper.gameObject.AddComponent<PlanarSketchCanvas>();
        Transform tools = CreatePlanarRow("Sketch2DTools");
        Button pen = null, eraser = null;
        pen = CreateButton("Sketch2DPen", tools, "Penna", () => {
            planarSketch.SetEraser(false);
            SetButtonColor(pen, selectedColor); SetButtonColor(eraser, idleColor);
        });
        eraser = CreateButton("Sketch2DEraser", tools, "Gomma", () => {
            planarSketch.SetEraser(true);
            SetButtonColor(pen, idleColor); SetButtonColor(eraser, selectedColor);
        });
        SetButtonColor(pen, selectedColor);
        CreateButton("Sketch2DUndo", tools, "Annulla", planarSketch.Undo);
        CreateButton("Sketch2DClear", tools, "Pulisci", planarSketch.Clear);
        CreateSliderRow("Spessore", planarPage.transform, 2, 18, 5, true, 1,
            value => planarSketch.radius = Mathf.RoundToInt(value));
        planarPrompt = CreatePromptField("Sketch2DPrompt", planarPage.transform, "Descrivi l'oggetto da generare...");
        planarPrompt.SetTextWithoutNotify(flaskSender != null ? flaskSender.aiPrompt : "");
        planarPrompt.onValueChanged.AddListener(value => { if (flaskSender != null) flaskSender.aiPrompt = value; });
        Transform actions = CreatePlanarRow("Sketch2DActions");
        CreateButton("Sketch2DDictate", actions, "Detta prompt", StartPromptDictation);
        CreateButton("Sketch2DGenerate", actions, "Genera immagine", GeneratePlanarSketch);
    }

    private Transform CreatePlanarRow(string name)
    {
        var row = CreateRect(name, planarPage.transform, new Vector2(0, 40));
        var layout = row.AddComponent<HorizontalLayoutGroup>();
        layout.spacing = 6;
        layout.childControlWidth = layout.childControlHeight = true;
        layout.childForceExpandWidth = layout.childForceExpandHeight = true;
        return row.transform;
    }

    private void GeneratePlanarSketch()
    {
        if (flaskSender == null) { SetStatus("Server non configurato."); return; }
        if (flaskSender.IsProcessing) { SetStatus("Attendi la generazione in corso."); return; }
        if (!planarSketch.HasInk) { SetStatus("Disegna prima qualcosa sul foglio."); return; }
        try
        {
            string folder = System.IO.Path.Combine(Application.persistentDataPath, "SketchCaptures");
            System.IO.Directory.CreateDirectory(folder);
            string path = System.IO.Path.Combine(folder, "sketch_2d.png");
            System.IO.File.WriteAllBytes(path, planarSketch.ExportPng());
            flaskSender.InviaAFlask(path);
        }
        catch (System.Exception error) { SetStatus("Impossibile inviare lo sketch: " + error.Message); }
    }

    private void BuildEditingPage()
    {
        AddText("EditHint", editingPage.transform, "SAM2 aggiunge parti. Pennello e gomma rifiniscono la stessa selezione.", 13, FontStyles.Normal, TextAlignmentOptions.Left, 28);
        GameObject frame = CreateRect("EditImageFrame", editingPage.transform, new Vector2(0, 330));
        AddImage(frame, surfaceColor, false);
        RawImage image = CreateRawImage("EditableImage", frame.transform, new Vector2(210, 210));
        image.rectTransform.anchorMin = image.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
        image.raycastTarget = true;
        image.color = Color.clear;
        RawImage overlay = CreateRawImage("SelectedMask", image.transform, Vector2.zero);
        overlay.rectTransform.anchorMin = Vector2.zero;
        overlay.rectTransform.anchorMax = Vector2.one;
        overlay.rectTransform.offsetMin = overlay.rectTransform.offsetMax = Vector2.zero;
        overlay.raycastTarget = false;
        overlay.color = Color.clear;

        editPrompt = CreatePromptField("EditPrompt", editingPage.transform, "Descrivi la modifica..." );

        imageEditor = gameObject.AddComponent<GeneratedImageEditor>();
        image.gameObject.AddComponent<ImageEditorPointerRelay>().editor = imageEditor;
        image.gameObject.AddComponent<MaskBrushController>().editor = imageEditor;
        imageEditor.image = image; imageEditor.overlay = overlay;
        imageEditor.promptInput = editPrompt;
        imageEditor.Status = SetStatus;
        imageEditor.Completed = HandleGenerationCompleted;
        Transform tools = CreateEditingRow("SelectionTools", 36);
        var toolButtons = new List<Button>();
        string[] captions = { "SAM2 +", "Pennello", "Gomma" };
        for (int i = 0; i < captions.Length; i++)
        {
            int index = i;
            Button button = CreateButton("Tool" + i, tools, captions[i], () =>
            {
                imageEditor.SetTool((GeneratedImageEditor.SelectionTool)index);
                for (int j = 0; j < toolButtons.Count; j++) SetButtonColor(toolButtons[j], j == (int)imageEditor.Tool ? selectedColor : idleColor);
            });
            toolButtons.Add(button);
            SetButtonColor(button, i == 0 ? selectedColor : idleColor);
        }
        CreateSliderRow("Raggio pennello", editingPage.transform, 4, 128, 24, true, 1, value => imageEditor.brushRadius = Mathf.RoundToInt(value));
        Transform actions = CreateEditingRow("EditActions", 40);
        CreateButton("DictateEdit", actions, "Detta", StartPromptDictation);
        imageEditor.resetButton = CreateButton("ResetSelection", actions, "Azzera", imageEditor.ResetSelection);
        imageEditor.applyButton = CreateButton("ApplyEdit", actions, "Applica", imageEditor.ApplyEdit);
        imageEditor.applyButton.interactable = false;
        imageEditor.resetButton.interactable = false;
    }

    private TMP_InputField CreatePromptField(string name, Transform parent, string hint)
    {
        GameObject field = CreateRect(name, parent, new Vector2(0, 52));
        Image background = AddImage(field, surfaceColor, true);
        TMP_InputField input = field.AddComponent<TMP_InputField>();
        input.targetGraphic = background;
        GameObject viewport = CreateRect("Viewport", field.transform, Vector2.zero);
        RectTransform viewRect = (RectTransform)viewport.transform;
        viewRect.anchorMin = Vector2.zero; viewRect.anchorMax = Vector2.one;
        viewRect.offsetMin = new Vector2(8, 4); viewRect.offsetMax = new Vector2(-8, -4);
        viewport.AddComponent<RectMask2D>();
        TextMeshProUGUI text = AddText("Text", viewport.transform, "", 14, FontStyles.Normal, TextAlignmentOptions.TopLeft, 44);
        text.rectTransform.anchorMin = Vector2.zero; text.rectTransform.anchorMax = Vector2.one;
        text.rectTransform.offsetMin = text.rectTransform.offsetMax = Vector2.zero;
        TextMeshProUGUI placeholder = AddText("Placeholder", viewport.transform, hint, 14, FontStyles.Italic, TextAlignmentOptions.TopLeft, 44);
        placeholder.rectTransform.anchorMin = Vector2.zero; placeholder.rectTransform.anchorMax = Vector2.one;
        placeholder.rectTransform.offsetMin = placeholder.rectTransform.offsetMax = Vector2.zero;
        placeholder.color = Color.gray;
        input.textViewport = viewRect;
        input.textComponent = text;
        input.placeholder = placeholder;
        input.lineType = TMP_InputField.LineType.MultiLineNewline;
        input.characterLimit = 2000;

        promptKeyboard.Bind(input);
        return input;
    }

    private Transform CreateEditingRow(string name, float height)
    {
        GameObject row = CreateRect(name, editingPage.transform, new Vector2(0, height));
        var layout = row.AddComponent<HorizontalLayoutGroup>();
        layout.spacing = 6;
        layout.childControlWidth = layout.childControlHeight = true;
        layout.childForceExpandWidth = layout.childForceExpandHeight = true;
        return row.transform;
    }

    private GameObject CreatePage(string name)
    {
        GameObject page = CreateRect(name, rootPanel.transform, new Vector2(0, panelSize.y - 176f));
        VerticalLayoutGroup layout = page.AddComponent<VerticalLayoutGroup>();
        layout.spacing = 10;
        layout.childControlWidth = true;
        layout.childControlHeight = false;
        layout.childForceExpandWidth = true;
        layout.childForceExpandHeight = false;
        return page;
    }

    private void BuildParametersPage()
    {
        generationSnapToggle = CreateToggle("GenerationSpatialSnap", parametersPage.transform,
            "Snap disegno nello spazio", fingerTrailTrigger != null && fingerTrailTrigger.SnapEnabled);
        generationSnapToggle.interactable = fingerTrailTrigger != null;
        generationSnapToggle.onValueChanged.AddListener(enabled => {
            if (fingerTrailTrigger != null) fingerTrailTrigger.SnapEnabled = enabled;
        });
        AddText("PromptLabel", parametersPage.transform, "Prompt corrente", 16, FontStyles.Bold, TextAlignmentOptions.Left, 24);
        string prompt = flaskSender != null ? flaskSender.aiPrompt : "";
        generationPrompt = CreatePromptField("GenerationPrompt", parametersPage.transform, "Descrivi l'oggetto...");
        generationPrompt.SetTextWithoutNotify(prompt);
        generationPrompt.onValueChanged.AddListener(value => { if (flaskSender != null) flaskSender.aiPrompt = value; });

        AddText("ActionsLabel", parametersPage.transform, "Comandi rapidi", 16, FontStyles.Bold, TextAlignmentOptions.Left, 24);

        GameObject actionsRow = CreateRect("ActionsRow", parametersPage.transform, new Vector2(0, 42));
        HorizontalLayoutGroup actionsLayout = actionsRow.AddComponent<HorizontalLayoutGroup>();
        actionsLayout.spacing = 8;
        actionsLayout.childControlWidth = true;
        actionsLayout.childControlHeight = true;
        actionsLayout.childForceExpandWidth = true;
        actionsLayout.childForceExpandHeight = true;

        handednessButton = CreateButton("HandednessButton", actionsRow.transform, "Cambia mano", ToggleHandedness);
        microphoneButton = CreateButton("MicrophoneButton", actionsRow.transform, "Microfono", StartPromptDictation);

        CreateSliderRow("Strength", parametersPage.transform, 0f, 1f, flaskSender != null ? flaskSender.strength : 0.8f, false, 0.05f, value =>
        {
            if (flaskSender != null)
            {
                flaskSender.SetStrength(value);
            }
        });

        CreateSliderRow("Start percent", parametersPage.transform, 0f, 0.95f, flaskSender != null ? flaskSender.startPercent : 0f, false, 0.05f, value =>
        {
            if (flaskSender != null) flaskSender.SetStartPercent(value);
        });

        CreateSliderRow("End percent", parametersPage.transform, 0.05f, 1f, flaskSender != null ? flaskSender.endPercent : 0.9f, false, 0.05f, value =>
        {
            if (flaskSender != null)
            {
                flaskSender.SetEndPercent(value);
            }
        });

        CreateSliderRow("CFG", parametersPage.transform, 1f, 30f, flaskSender != null ? flaskSender.cfg : 7f, false, 0.5f, value =>
        {
            if (flaskSender != null)
            {
                flaskSender.SetCFG(value);
            }
        });

        CreateSliderRow("Steps", parametersPage.transform, 1f, 100f, flaskSender != null ? flaskSender.steps : 20f, true, 1f, value =>
        {
            if (flaskSender != null)
            {
                flaskSender.SetSteps(value);
            }
        });

        AddText("Hint", parametersPage.transform, "Disegna e premi il grilletto della mano opposta per generare l'immagine. Se il prompt e' vuoto viene usato: single object.", 13, FontStyles.Normal, TextAlignmentOptions.Left, 90);
    }

    private void BuildPreviewPage()
    {
        AddText("PreviewLabel", previewPage.transform, "Preview ultima generazione", 16, FontStyles.Bold, TextAlignmentOptions.Left, 24);

        GameObject previewFrame = CreateRect("LatestPreviewFrame", previewPage.transform, new Vector2(0, 310));
        AddImage(previewFrame, surfaceColor, false);
        latestPreview = CreateRawImage("LatestPreview", previewFrame.transform, new Vector2(300, 300));
        latestPreview.rectTransform.anchorMin = new Vector2(0.5f, 0.5f);
        latestPreview.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
        latestPreview.rectTransform.anchoredPosition = Vector2.zero;
        latestPreview.color = new Color(1f, 1f, 1f, 0f);

        latestInfoText = AddText("LatestInfo", previewPage.transform, "Nessuna immagine generata.", 13, FontStyles.Normal, TextAlignmentOptions.Left, 48);

        AddText("HistoryLabel", previewPage.transform, "Cronologia ultime 4", 16, FontStyles.Bold, TextAlignmentOptions.Left, 24);

        GameObject historyGrid = CreateRect("HistoryGrid", previewPage.transform, new Vector2(0, 95));
        HorizontalLayoutGroup historyLayout = historyGrid.AddComponent<HorizontalLayoutGroup>();
        historyLayout.spacing = 8;
        historyLayout.childControlWidth = true;
        historyLayout.childControlHeight = true;
        historyLayout.childForceExpandWidth = true;
        historyLayout.childForceExpandHeight = true;

        for (int i = 0; i < maxHistory; i++)
        {
            historySlots.Add(CreateHistorySlot(historyGrid.transform, i));
        }

        generate3DButton = CreateButton("Generate3DButton", previewPage.transform, "Genera modello 3D", SendSelectedToTrellis);
        generate3DButton.interactable = false;
        SetButtonColor(generate3DButton, new Color(0.22f, 0.22f, 0.24f, 1f));

        SetStatus("Seleziona una preview per abilitarne l'invio a Trellis.");
    }

    private void HandleGenerationCompleted(GeneratedImageResult result)
    {
        history.Insert(0, result);
        while (history.Count > maxHistory)
        {
            GeneratedImageResult removed = history[history.Count - 1];
            history.RemoveAt(history.Count - 1);
            if (removed.texture != null && removed != selectedResult)
            {
                Destroy(removed.texture);
            }
        }

        SelectResult(result);
        ShowPage(previewPage);
        SetStatus("Nuova immagine aggiunta alla cronologia.");
    }

    private void HandleGenerationStarted()
    {
        ShowPage(previewPage);
        SetStatus("Generazione immagine in corso...");
    }

    private void HandleGenerationFailed(string message)
    {
        SetStatus("Errore generazione: " + message);
        ShowPage(previewPage);
    }

    private void SelectResult(GeneratedImageResult result)
    {
        selectedResult = result;
        if (imageEditor != null) imageEditor.SetSource(result);
        UpdateHistoryUI();
    }

    private void SendSelectedToTrellis()
    {
        if (selectedResult == null)
        {
            SetStatus("Seleziona prima una immagine.");
            return;
        }

        try
        {
            TrellisGenerationPayload.Capture(selectedResult);
            GenerationHistorySession.Save(SceneManager.GetActiveScene().path, history, selectedResult);
        }
        catch (System.Exception exception)
        {
            SetStatus("Impossibile preparare l'immagine per Trellis.");
            Debug.LogError("[GenerationHistoryUI] Errore payload Trellis: " + exception);
            return;
        }

        SetStatus("Apro la scena di generazione 3D...");
        try
        {
            XRSceneRigPersistence.PreserveForTrellisScene();
            SceneManager.LoadScene(trellisSceneName);
        }
        catch (System.Exception exception)
        {
            SetStatus("Scena 3D non caricabile: " + trellisSceneName);
            Debug.LogError(exception);
        }
    }
    private void ToggleHandedness()
    {
        ResolveSceneReferences();

        if (fingerTrailTrigger == null)
        {
            SetStatus("Script cambio mano non trovato nella scena.");
            return;
        }

        fingerTrailTrigger.ToggleHandedness();
        SetStatus("Mano di disegno invertita.");
    }

    private void StartPromptDictation()
    {
        dictatingEdit = IsImageEditing;
        Debug.Log("[GenerationHistoryUI] Bottone microfono premuto.");
        ResolveSceneReferences();

        if (dictationPromptController == null)
        {
            SetStatus("Controller microfono non trovato nella scena.");
            return;
        }

        dictationPromptController.ToggleDictation();
    }

    private bool HasMicrophonePermission()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        return MicPermissionsManager.HasMicPermission();
#else
        return Application.HasUserAuthorization(UserAuthorization.Microphone);
#endif
    }

    private void RequestMicrophonePermission()
    {
        if (waitingForMicPermission)
        {
            SetStatus("In attesa del permesso microfono...");
            return;
        }

        waitingForMicPermission = true;
        SetStatus("Autorizza il microfono nel popup di sistema.");

#if UNITY_ANDROID && !UNITY_EDITOR
        MicPermissionsManager.RequestMicPermission(_ =>
        {
            waitingForMicPermission = false;
            if (MicPermissionsManager.HasMicPermission())
            {
                SetStatus("Permesso microfono concesso. Riavvio ascolto...");
                StartPromptDictation();
            }
            else
            {
                SetStatus("Permesso microfono negato nelle impostazioni del Quest.");
            }
        });
#else
        StartCoroutine(RequestEditorMicrophonePermission());
#endif
    }

#if !UNITY_ANDROID || UNITY_EDITOR
    private IEnumerator RequestEditorMicrophonePermission()
    {
        yield return Application.RequestUserAuthorization(UserAuthorization.Microphone);
        waitingForMicPermission = false;

        if (Application.HasUserAuthorization(UserAuthorization.Microphone))
        {
            SetStatus("Permesso microfono concesso. Riavvio ascolto...");
            StartPromptDictation();
        }
        else
        {
            SetStatus("Permesso microfono negato sul computer.");
        }
    }
#endif

    private void HandleDictationStarted()
    {
        SetStatus("Microfono in ascolto...");
    }

    private void HandleDictationStopped()
    {
        if (!receivedTranscription)
        {
            SetStatus(GetNoTranscriptionStatus("Ascolto terminato"));
        }
    }

    private void HandleDictationStoppedDueToInactivity()
    {
        if (!receivedTranscription)
        {
            SetStatus(GetNoTranscriptionStatus("Ascolto fermato per inattivita'"));
        }
    }

    private void HandleDictationStoppedDueToTimeout()
    {
        if (!receivedTranscription)
        {
            SetStatus("Ascolto fermato per timeout.");
        }
    }

    private void HandleWakeThresholdHit()
    {
        reachedVoiceThreshold = true;
        SetStatus("Voce rilevata, trascrizione in corso...");
    }

    private void HandleMicLevelChanged(float level)
    {
        if (receivedTranscription || Time.time - lastMicLevelStatusTime < 0.4f)
        {
            return;
        }

        lastMicLevelStatusTime = Time.time;
        maxMicLevelDuringRequest = Mathf.Max(maxMicLevelDuringRequest, level);
        if (level > 0.001f)
        {
            SetStatus($"Microfono riceve audio ({level:0.000}).");
        }
    }

    private string GetNoTranscriptionStatus(string prefix)
    {
        if (maxMicLevelDuringRequest <= 0.001f)
        {
            return $"{prefix}: nessun audio dal microfono.";
        }

        return reachedVoiceThreshold
            ? $"{prefix}: audio ricevuto, ma nessuna trascrizione."
            : $"{prefix}: audio troppo basso ({maxMicLevelDuringRequest:0.000}).";
    }

    private void HandlePartialTranscription(string text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            SetStatus("Sto ascoltando: " + text);
        }
    }

    private void HandleFullTranscription(string text)
    {
        ApplyTranscription(text);
    }

    private void HandleUserPartialTranscription(string userId, string text)
    {
        HandlePartialTranscription(text);
    }

    private void HandleUserFullTranscription(string userId, string text)
    {
        ApplyTranscription(text);
    }

    private void HandleDictationError(string errorType, string message)
    {
        SetStatus("Errore dictation: " + errorType + " - " + message);
        Debug.LogWarning("[GenerationHistoryUI] Dictation error: " + errorType + " - " + message);
    }

    private void HandleDictationRequestFailed(VoiceServiceRequest request)
    {
        string message = request != null && request.Results != null ? request.Results.Message : "";
        SetStatus("Richiesta dictation fallita: " + (string.IsNullOrWhiteSpace(message) ? "nessun dettaglio." : message));
    }

    private void HandleDictationFullResponse(WitResponseNode response)
    {
        string transcription = ExtractTranscription(response);
        if (!string.IsNullOrWhiteSpace(transcription))
        {
            ApplyTranscription(transcription);
            return;
        }

        SetStatus("Risposta Meta ricevuta, ma senza testo trascritto.");
        Debug.LogWarning("[GenerationHistoryUI] Dictation response senza trascrizione: " + (response != null ? response.ToString() : "null"));
    }

    private void HandleDictationComplete(VoiceServiceRequest request)
    {
        if (receivedTranscription || request == null)
        {
            return;
        }

        string transcription = ExtractTranscription(request);
        if (!string.IsNullOrWhiteSpace(transcription))
        {
            ApplyTranscription(transcription);
            return;
        }

        string message = request.Results != null ? request.Results.Message : "";
        string suffix = string.IsNullOrWhiteSpace(message) ? "" : " " + message;
        SetStatus($"Dictation completata senza testo. Stato: {request.State}.{suffix}");
    }

    private void ApplyTranscription(string text)
    {
        if (dictatingEdit)
        {
            if (!string.IsNullOrWhiteSpace(text) && editPrompt != null)
            {
                editPrompt.text = text.Trim();
                receivedTranscription = true;
                SetStatus("Modifica trascritta. Controlla il testo e premi Applica.");
            }
            return;
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            SetStatus("Trascrizione vuota.");
            return;
        }

        receivedTranscription = true;
        if (flaskSender != null)
        {
            flaskSender.SetPromptFromDictation(text);
        }

        RefreshPromptText();
        SetStatus("Prompt acquisito: " + text);
    }

    private string ExtractTranscription(VoiceServiceRequest request)
    {
        if (request == null)
        {
            return "";
        }

        if (request.Results != null)
        {
            if (!string.IsNullOrWhiteSpace(request.Results.Transcription))
            {
                return request.Results.Transcription;
            }

            string[] finalTranscriptions = request.Results.FinalTranscriptions;
            if (finalTranscriptions != null)
            {
                for (int i = finalTranscriptions.Length - 1; i >= 0; i--)
                {
                    if (!string.IsNullOrWhiteSpace(finalTranscriptions[i]))
                    {
                        return finalTranscriptions[i];
                    }
                }
            }
        }

        return ExtractTranscription(request.ResponseData);
    }

    private string ExtractTranscription(WitResponseNode response)
    {
        if (response == null)
        {
            return "";
        }

        string transcription = response.GetTranscription();
        if (!string.IsNullOrWhiteSpace(transcription))
        {
            return transcription;
        }

        string[] fallbackKeys = { "text", "_text", "transcription", "utterance" };
        for (int i = 0; i < fallbackKeys.Length; i++)
        {
            string value = GetResponseString(response, fallbackKeys[i]);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return "";
    }

    private string GetResponseString(WitResponseNode response, string key)
    {
        if (response == null || response.AsObject == null || !response.AsObject.HasChild(key))
        {
            return "";
        }

        return response[key].Value;
    }

    private void UpdateHistoryUI()
    {
        if (latestPreview != null)
        {
            latestPreview.texture = selectedResult != null ? selectedResult.texture : null;
            if (selectedResult?.texture != null)
            {
                float scale = Mathf.Min(340f / selectedResult.texture.width, 300f / selectedResult.texture.height);
                latestPreview.rectTransform.sizeDelta = new Vector2(selectedResult.texture.width, selectedResult.texture.height) * scale;
            }
            latestPreview.color = selectedResult != null ? Color.white : new Color(1f, 1f, 1f, 0f);
        }

        if (latestInfoText != null)
        {
            latestInfoText.text = selectedResult == null
                ? "Nessuna immagine generata."
                : selectedResult.isEdited ? $"Modificata: {selectedResult.generatedAt}\n{selectedResult.prompt}"
                : $"Selezionata: {selectedResult.generatedAt}\nCFG {selectedResult.cfg:0.##} | Strength {selectedResult.strength:0.##} | Steps {selectedResult.steps}\nControlNet {selectedResult.startPercent:0.##}-{selectedResult.endPercent:0.##}";
        }

        for (int i = 0; i < historySlots.Count; i++)
        {
            GeneratedImageResult result = i < history.Count ? history[i] : null;
            historySlots[i].SetResult(result, result != null && result == selectedResult, SelectResult);
        }

        if (generate3DButton != null)
        {
            generate3DButton.interactable = selectedResult != null;
            var label = generate3DButton.GetComponentInChildren<TextMeshProUGUI>();
            if (label != null) label.text = TrellisGenerationPayload.HasCachedModel(selectedResult) ? "Apri modello 3D" : "Genera modello 3D";
            SetButtonColor(generate3DButton, selectedResult != null ? selectedColor : new Color(0.22f, 0.22f, 0.24f, 1f));
        }
    }

    private void ShowPage(GameObject page)
    {
        IsSelectingMode = page == modeSelectionPage;
        bool meshMode = page == spatialMeshPage || page == spatialTexturePage || page == spatialToolsPage;
        if (spatialTabs != null) spatialTabs.SetActive(meshMode);
        if (spatialFeedback != null) spatialFeedback.SetActive(meshMode);
        if (spatialTexturePage != null) spatialTexturePage.SetActive(page == spatialTexturePage);
        if (spatialToolsPage != null) spatialToolsPage.SetActive(page == spatialToolsPage);
        SetButtonColor(meshPageTab, page == spatialMeshPage ? selectedColor : idleColor);
        SetButtonColor(texturePageTab, page == spatialTexturePage ? selectedColor : idleColor);
        SetButtonColor(toolsPageTab, page == spatialToolsPage ? selectedColor : idleColor);
        if (modeSelectionPage != null) modeSelectionPage.SetActive(IsSelectingMode);
        if (modeTabs != null) modeTabs.SetActive(!IsSelectingMode && !meshMode);
        if (spatialMeshTab != null) spatialMeshTab.gameObject.SetActive(false);
        if (changeModeButton != null) changeModeButton.gameObject.SetActive(!IsSelectingMode);
        if (IsSelectingMode) SetStatus("Scegli come creare il tuo modello 3D.");
        float height = IsSelectingMode ? 550f : page == spatialToolsPage ? 1030f : page == spatialTexturePage ? 980f : meshMode ? 930f : page == parametersPage ? panelSize.y + 100f : page == planarPage ? 860f : page == previewPage ? 830f : 850f;
        ((RectTransform)rootPanel.transform).SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, height);
        if (page != null)
            ((RectTransform)page.transform).SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, height - (IsSelectingMode ? 134f : meshMode ? 356f : 226f));
        if (promptKeyboard != null) promptKeyboard.Close();
        IsImageEditing = page != null && page == editingPage;
        IsSpatialMeshMode = meshMode;
        if (spatialMeshClient != null) spatialMeshClient.SetPreviewVisibility(IsSpatialMeshMode);
        if (spatialMeshPage != null) spatialMeshPage.SetActive(page == spatialMeshPage);
        if (spatialMeshTab != null) SetButtonColor(spatialMeshTab, IsSpatialMeshMode ? selectedColor : idleColor);
        IsPlanarSketching = page != null && page == planarPage;
        if (planarPage != null) planarPage.SetActive(IsPlanarSketching);
        if (planarTabButton != null) SetButtonColor(planarTabButton, IsPlanarSketching ? selectedColor : idleColor);
        if (IsPlanarSketching) SetStatus("Disegna sul foglio. La generazione usa il prompt e i parametri SDXL correnti.");
        if (editingPage != null) editingPage.SetActive(IsImageEditing);
        if (IsImageEditing)
        {
            imageEditor.SetSource(selectedResult);
            SetStatus(imageEditor.IsBusy ? "Richiesta in corso: puoi cambiare scheda mentre aspetti." : selectedResult == null ? "Genera o seleziona prima un'immagine nella Preview." : "Tocca la parte da modificare.");
        }
        if (editingTabButton != null) SetButtonColor(editingTabButton, IsImageEditing ? selectedColor : idleColor);
        RefreshPromptText();

        if (parametersPage != null)
        {
            parametersPage.SetActive(page == parametersPage);
        }

        if (previewPage != null)
        {
            previewPage.SetActive(page == previewPage);
        }

        SetButtonColor(parametersTabButton, page == parametersPage ? selectedColor : idleColor);
        SetButtonColor(previewTabButton, page == previewPage ? selectedColor : idleColor);
        EnsureCanvasInteractionBounds();
    }

    private void EnsureCanvasInteractionBounds()
    {
        if (targetCanvas == null || targetCanvas.renderMode != RenderMode.WorldSpace || rootPanel == null)
            return;

        // Meta's canvas interaction surface uses the Canvas rect, not the child panel rect.
        // Taller pages must remain inside that surface, including the navigation buttons.
        RectTransform canvasRect = (RectTransform)targetCanvas.transform;
        Canvas.ForceUpdateCanvases();
        Vector3[] corners = new Vector3[4];
        ((RectTransform)rootPanel.transform).GetWorldCorners(corners);
        float halfWidth = 0f, halfHeight = 0f;
        foreach (Vector3 corner in corners)
        {
            Vector3 local = canvasRect.InverseTransformPoint(corner);
            halfWidth = Mathf.Max(halfWidth, Mathf.Abs(local.x));
            halfHeight = Mathf.Max(halfHeight, Mathf.Abs(local.y));
        }
        float horizontalExtent = Mathf.Max(0.01f, Mathf.Min(canvasRect.pivot.x, 1f - canvasRect.pivot.x));
        float verticalExtent = Mathf.Max(0.01f, Mathf.Min(canvasRect.pivot.y, 1f - canvasRect.pivot.y));
        canvasRect.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal,
            Mathf.Max(canvasRect.rect.width, (halfWidth + 1f) / horizontalExtent));
        canvasRect.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical,
            Mathf.Max(canvasRect.rect.height, (halfHeight + 1f) / verticalExtent));
        Canvas.ForceUpdateCanvases();
        canvasRect.GetWorldCorners(corners);
        foreach (var clipper in targetCanvas.GetComponentsInChildren<Oculus.Interaction.Surfaces.BoundsClipper>(true))
        {
            Bounds bounds = new Bounds(clipper.Position, clipper.Size);
            foreach (Vector3 corner in corners)
                bounds.Encapsulate(clipper.transform.InverseTransformPoint(corner));
            clipper.Position = bounds.center;
            clipper.Size = bounds.size;
        }
    }

    private void RefreshPromptText()
    {
        if (generationPrompt == null || flaskSender == null)
        {
            return;
        }

        if (generationPrompt.text != flaskSender.aiPrompt) generationPrompt.text = flaskSender.aiPrompt ?? "";
        if (planarPrompt != null && planarPrompt.text != (flaskSender.aiPrompt ?? ""))
            planarPrompt.SetTextWithoutNotify(flaskSender.aiPrompt ?? "");
    }

    private void SetStatus(string message)
    {
        Debug.Log("[GenerationHistoryUI] Stato: " + message);
        if (statusText != null)
        {
            statusText.text = message;
        }
    }

    private void CreateSliderRow(string label, Transform parent, float min, float max, float value, bool wholeNumbers, float stepSize, UnityEngine.Events.UnityAction<float> onChanged)
    {
        GameObject row = CreateRect(label + "Row", parent, new Vector2(0, 58));
        VerticalLayoutGroup rowLayout = row.AddComponent<VerticalLayoutGroup>();
        rowLayout.spacing = 4;
        rowLayout.childControlWidth = true;
        rowLayout.childControlHeight = false;
        rowLayout.childForceExpandWidth = true;

        float initialValue = SnapSliderValue(value, min, max, stepSize, wholeNumbers);
        TextMeshProUGUI valueText = AddText(label + "Value", row.transform, $"{label}: {initialValue:0.##}", 13, FontStyles.Normal, TextAlignmentOptions.Left, 20);
        Slider slider = CreateSlider(label + "Slider", row.transform, min, max, initialValue, wholeNumbers);
        slider.onValueChanged.AddListener(newValue =>
        {
            float snappedValue = SnapSliderValue(newValue, min, max, stepSize, wholeNumbers);
            if (!Mathf.Approximately(slider.value, snappedValue))
            {
                slider.SetValueWithoutNotify(snappedValue);
            }

            valueText.text = $"{label}: {snappedValue:0.##}";
            onChanged?.Invoke(snappedValue);
        });
    }

    private float SnapSliderValue(float value, float min, float max, float stepSize, bool wholeNumbers)
    {
        float effectiveStep = wholeNumbers ? 1f : Mathf.Max(0.0001f, stepSize);
        float snapped = min + Mathf.Round((value - min) / effectiveStep) * effectiveStep;
        snapped = Mathf.Clamp(snapped, min, max);
        return wholeNumbers ? Mathf.Round(snapped) : Mathf.Round(snapped * 100f) / 100f;
    }

    private Slider CreateSlider(string name, Transform parent, float min, float max, float value, bool wholeNumbers)
    {
        GameObject sliderObject = CreateRect(name, parent, new Vector2(0, 26));
        Slider slider = sliderObject.AddComponent<Slider>();
        slider.minValue = min;
        slider.maxValue = max;
        slider.value = value;
        slider.wholeNumbers = wholeNumbers;

        GameObject background = CreateRect("Background", sliderObject.transform, new Vector2(0, 10));
        RectTransform backgroundRect = background.GetComponent<RectTransform>();
        backgroundRect.anchorMin = new Vector2(0f, 0.5f);
        backgroundRect.anchorMax = new Vector2(1f, 0.5f);
        backgroundRect.offsetMin = new Vector2(0f, -5f);
        backgroundRect.offsetMax = new Vector2(0f, 5f);
        AddImage(background, new Color(0.3f, 0.31f, 0.34f, 1f), false);

        GameObject fillArea = CreateRect("Fill Area", sliderObject.transform, Vector2.zero);
        RectTransform fillAreaRect = fillArea.GetComponent<RectTransform>();
        fillAreaRect.anchorMin = new Vector2(0f, 0.5f);
        fillAreaRect.anchorMax = new Vector2(1f, 0.5f);
        fillAreaRect.offsetMin = new Vector2(0f, -5f);
        fillAreaRect.offsetMax = new Vector2(0f, 5f);

        GameObject fill = CreateRect("Fill", fillArea.transform, Vector2.zero);
        AddImage(fill, selectedColor, false);
        slider.fillRect = fill.GetComponent<RectTransform>();

        GameObject handle = CreateRect("Handle", sliderObject.transform, new Vector2(18, 18));
        Image handleImage = AddImage(handle, Color.white, true);
        slider.handleRect = handle.GetComponent<RectTransform>();
        slider.targetGraphic = handleImage;
        return slider;
    }

    private Toggle CreateToggle(string name, Transform parent, string label, bool value)
    {
        GameObject toggleObject = CreateRect(name, parent, new Vector2(0, 34));
        Toggle toggle = toggleObject.AddComponent<Toggle>();

        HorizontalLayoutGroup layout = toggleObject.AddComponent<HorizontalLayoutGroup>();
        layout.spacing = 8;
        layout.childControlWidth = false;
        layout.childControlHeight = true;
        layout.childForceExpandWidth = false;

        GameObject checkmarkBox = CreateRect("Box", toggleObject.transform, new Vector2(24, 24));
        Image boxImage = AddImage(checkmarkBox, idleColor, true);

        GameObject checkmark = CreateRect("Checkmark", checkmarkBox.transform, new Vector2(16, 16));
        Image checkImage = AddImage(checkmark, selectedColor, false);

        AddText("Label", toggleObject.transform, label, 14, FontStyles.Normal, TextAlignmentOptions.Left, 28);

        toggle.targetGraphic = boxImage;
        toggle.graphic = checkImage;
        toggle.isOn = value;
        return toggle;
    }

    private HistorySlot CreateHistorySlot(Transform parent, int index)
    {
        GameObject slotObject = CreateRect("HistorySlot_" + index, parent, new Vector2(82, 82));
        Image background = AddImage(slotObject, idleColor, true);
        Button button = slotObject.AddComponent<Button>();
        button.targetGraphic = background;

        RawImage image = CreateRawImage("Image", slotObject.transform, new Vector2(72, 72));
        image.raycastTarget = false;
        return new HistorySlot(button, background, image, idleColor, selectedColor);
    }

    private Button CreateButton(string name, Transform parent, string label, UnityEngine.Events.UnityAction onClick)
    {
        GameObject buttonObject = CreateRect(name, parent, new Vector2(0, 40));
        Image image = AddImage(buttonObject, idleColor, true);
        Button button = buttonObject.AddComponent<Button>();
        button.targetGraphic = image;
        button.onClick.AddListener(() =>
        {
            Debug.Log("[GenerationHistoryUI] Click UI: " + name);
            onClick?.Invoke();
        });
        TextMeshProUGUI buttonLabel = AddText("Label", buttonObject.transform, label, 15, FontStyles.Bold, TextAlignmentOptions.Center, 36);
        RectTransform labelRect = buttonLabel.rectTransform;
        labelRect.anchorMin = Vector2.zero;
        labelRect.anchorMax = Vector2.one;
        labelRect.offsetMin = Vector2.zero;
        labelRect.offsetMax = Vector2.zero;
        return button;
    }

    private TextMeshProUGUI AddText(string name, Transform parent, string text, int size, FontStyles style, TextAlignmentOptions alignment, float height)
    {
        GameObject textObject = CreateRect(name, parent, new Vector2(320, height));
        TextMeshProUGUI label = textObject.AddComponent<TextMeshProUGUI>();
        label.text = text;
        label.fontSize = size;
        label.fontStyle = style;
        label.alignment = alignment;
        label.color = Color.white;
        label.textWrappingMode = TextWrappingModes.Normal;
        label.raycastTarget = false;
        return label;
    }

    private RawImage CreateRawImage(string name, Transform parent, Vector2 size)
    {
        GameObject imageObject = CreateRect(name, parent, size);
        RawImage rawImage = imageObject.AddComponent<RawImage>();
        rawImage.color = Color.white;
        rawImage.raycastTarget = false;
        return rawImage;
    }

    private Image AddImage(GameObject target, Color color, bool raycastTarget = false)
    {
        Image image = target.AddComponent<Image>();
        image.color = color;
        image.raycastTarget = raycastTarget;
        return image;
    }

    private GameObject CreateRect(string name, Transform parent, Vector2 size)
    {
        GameObject obj = new GameObject(name, typeof(RectTransform));
        obj.transform.SetParent(parent, false);
        RectTransform rect = obj.GetComponent<RectTransform>();
        rect.sizeDelta = size;
        rect.localScale = Vector3.one;
        return obj;
    }

    private void SetButtonColor(Button button, Color color)
    {
        if (button == null || button.targetGraphic == null)
        {
            return;
        }

        button.targetGraphic.color = color;
    }

    private class HistorySlot
    {
        private readonly Button button;
        private readonly Image background;
        private readonly RawImage image;
        private readonly Color idleColor;
        private readonly Color selectedColor;
        private GeneratedImageResult result;

        public HistorySlot(Button button, Image background, RawImage image, Color idleColor, Color selectedColor)
        {
            this.button = button;
            this.background = background;
            this.image = image;
            this.idleColor = idleColor;
            this.selectedColor = selectedColor;
        }

        public void SetResult(GeneratedImageResult newResult, bool selected, System.Action<GeneratedImageResult> onSelected)
        {
            result = newResult;
            image.texture = result != null ? result.texture : null;
            image.color = result != null ? Color.white : new Color(1f, 1f, 1f, 0f);
            background.color = selected ? selectedColor : idleColor;
            button.interactable = result != null;
            button.onClick.RemoveAllListeners();

            if (result != null)
            {
                button.onClick.AddListener(() => onSelected?.Invoke(result));
            }
        }
    }
}
