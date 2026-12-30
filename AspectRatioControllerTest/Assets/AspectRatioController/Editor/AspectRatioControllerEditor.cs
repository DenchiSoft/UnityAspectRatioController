#if UNITY_EDITOR
using System;
using System.Globalization;
using System.Reflection;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

[CustomEditor(typeof(AspectRatioController))]
[CanEditMultipleObjects]
public class AspectRatioControllerEditor : Editor
{
    private readonly struct AspectPreset
    {
        public readonly string Label;
        public readonly float Width;
        public readonly float Height;

        public AspectPreset(string label, float width, float height)
        {
            Label = label;
            Width = width;
            Height = height;
        }
    }

    private const string EventsFoldoutKey = "AspectRatioControllerEditor.EventsExpanded";
    private const float PresetMatchEpsilon = 0.001f;
    private const float IntegerEpsilon = 0.0001f;
    private const float MaxIntegerForFraction = 1000000f;
    private const long PlayModePollIntervalMs = 200;
    private const string AlignedFieldUssClassName = "unity-base-field__aligned";

    private readonly AspectPreset[] presets =
    {
        new AspectPreset("16:9", 16f, 9f),
        new AspectPreset("16:10", 16f, 10f),
        new AspectPreset("4:3", 4f, 3f),
        new AspectPreset("21:9", 21f, 9f),
        new AspectPreset("3:2", 3f, 2f),
        new AspectPreset("1:1", 1f, 1f),
        new AspectPreset("9:16", 9f, 16f)
    };

    // Reflect optional viewport properties so this editor compiles on master and feature branches alike.
    private PropertyInfo renderedViewportSizeProperty;
    private PropertyInfo renderedViewportRectProperty;

    private SerializedProperty aspectRatioWidthProp;
    private SerializedProperty aspectRatioHeightProp;
    private SerializedProperty minWidthPixelProp;
    private SerializedProperty minHeightPixelProp;
    private SerializedProperty maxWidthPixelProp;
    private SerializedProperty maxHeightPixelProp;
    private SerializedProperty allowFullscreenProp;
    private SerializedProperty allowWindowResizeProp;
    private SerializedProperty win32MaximizeBehaviorProp;
    private SerializedProperty letterboxOnAspectMismatchProp;
    private SerializedProperty letterboxColorProp;
    private SerializedProperty targetCameraProp;
    private SerializedProperty resolutionChangedEventProp;
    private SerializedProperty viewportRectChangedEventProp;
    private SerializedProperty fullscreenChangedEventProp;
    private SerializedProperty aspectRatioChangedEventProp;

    private Label ratioValueLabel;
    private Button[] presetButtons;
    private HelpBox ratioErrorBox;
    private HelpBox boundsNonPositiveBox;
    private HelpBox widthBoundsInvertedBox;
    private HelpBox heightBoundsInvertedBox;
    private HelpBox resizableWarningBox;
    private VisualElement letterboxOptionsGroup;

    private Label screenSizeValueLabel;
    private Label fullscreenValueLabel;
    private Label viewportSizeValueLabel;
    private Label viewportRectValueLabel;
    private Button applyRatioButton;

    private void OnEnable()
    {
        renderedViewportSizeProperty = typeof(AspectRatioController).GetProperty("RenderedViewportSize", BindingFlags.Public | BindingFlags.Instance);
        renderedViewportRectProperty = typeof(AspectRatioController).GetProperty("RenderedViewportRect", BindingFlags.Public | BindingFlags.Instance);

        aspectRatioWidthProp = serializedObject.FindProperty("aspectRatioWidth");
        aspectRatioHeightProp = serializedObject.FindProperty("aspectRatioHeight");
        minWidthPixelProp = serializedObject.FindProperty("minWidthPixel");
        minHeightPixelProp = serializedObject.FindProperty("minHeightPixel");
        maxWidthPixelProp = serializedObject.FindProperty("maxWidthPixel");
        maxHeightPixelProp = serializedObject.FindProperty("maxHeightPixel");
        allowFullscreenProp = serializedObject.FindProperty("allowFullscreen");
        allowWindowResizeProp = serializedObject.FindProperty("allowWindowResize");
        win32MaximizeBehaviorProp = serializedObject.FindProperty("win32MaximizeBehavior");
        letterboxOnAspectMismatchProp = serializedObject.FindProperty("letterboxOnAspectMismatch");
        letterboxColorProp = serializedObject.FindProperty("letterboxColor");
        targetCameraProp = serializedObject.FindProperty("targetCamera");
        resolutionChangedEventProp = serializedObject.FindProperty("resolutionChangedEvent");
        viewportRectChangedEventProp = serializedObject.FindProperty("viewportRectChangedEvent");
        fullscreenChangedEventProp = serializedObject.FindProperty("fullscreenChangedEvent");
        aspectRatioChangedEventProp = serializedObject.FindProperty("aspectRatioChangedEvent");
    }

    public override VisualElement CreateInspectorGUI()
    {
        var root = new VisualElement();
        root.Add(BuildAspectRatioSection());
        root.Add(BuildWindowBoundsSection());
        if (allowFullscreenProp != null)
        {
            root.Add(BuildWindowAndFullscreenSection());
        }

        if (win32MaximizeBehaviorProp != null)
        {
            root.Add(BuildWindowsSection());
        }

        if (HasAnyMacOSProperty())
        {
            root.Add(BuildMacOSSection());
        }

        if (HasAnyEventProperty())
        {
            root.Add(BuildEventsSection());
        }

        if (Application.isPlaying && targets.Length == 1)
        {
            root.Add(BuildPlayModeStatusSection());
            root.schedule.Execute(RefreshPlayModeStatus).Every(PlayModePollIntervalMs);
        }

        root.Bind(serializedObject);
        root.TrackSerializedObjectValue(serializedObject, _ => RefreshDynamicUI());
        root.RegisterCallback<AttachToPanelEvent>(_ => RefreshDynamicUI());
        root.RegisterCallback<FocusInEvent>(_ => RefreshDynamicUI());

        RefreshDynamicUI();
        if (Application.isPlaying && targets.Length == 1)
        {
            RefreshPlayModeStatus();
        }

        return root;
    }

    private VisualElement BuildAspectRatioSection()
    {
        Box section = CreateSection("Aspect Ratio");

        if (aspectRatioWidthProp == null || aspectRatioHeightProp == null)
        {
            section.Add(new HelpBox("Aspect ratio properties were not found on this component.", HelpBoxMessageType.Warning));
            return section;
        }

        section.Add(CreatePropertyField(aspectRatioWidthProp, "Width", "Target aspect ratio width."));
        section.Add(CreatePropertyField(aspectRatioHeightProp, "Height", "Target aspect ratio height."));

        var ratioRow = new VisualElement();
        ratioRow.style.flexDirection = FlexDirection.Row;
        ratioRow.style.alignItems = Align.Center;
        ratioRow.style.marginTop = 3f;
        ratioRow.style.marginBottom = 4f;

        var ratioTitle = new Label("Ratio");
        ratioTitle.style.minWidth = 120f;
        ratioTitle.style.marginLeft = 3f;
        ratioRow.Add(ratioTitle);

        ratioValueLabel = new Label();
        ratioValueLabel.style.flexGrow = 1f;
        ratioValueLabel.style.unityFontStyleAndWeight = FontStyle.Bold;
        ratioRow.Add(ratioValueLabel);

        var swapButton = new Button(SwapAspectRatioAcrossTargets)
        {
            text = "Swap W↔H",
            tooltip = "Swap aspect ratio width and height."
        };
        swapButton.style.marginLeft = 4f;
        ratioRow.Add(swapButton);
        section.Add(ratioRow);

        var presetRow = new VisualElement();
        presetRow.style.flexDirection = FlexDirection.Row;
        presetRow.style.flexWrap = Wrap.Wrap;
        presetRow.style.marginTop = 2f;

        presetButtons = new Button[presets.Length];
        for (int i = 0; i < presets.Length; i++)
        {
            AspectPreset preset = presets[i];
            var button = new Button(() => ApplyPreset(preset.Width, preset.Height))
            {
                text = preset.Label,
                tooltip = string.Format(CultureInfo.InvariantCulture, "Set aspect ratio to {0}.", preset.Label)
            };
            button.style.flexGrow = 1f;
            button.style.minWidth = 46f;
            button.style.marginLeft = 1f;
            button.style.marginRight = 1f;
            button.style.marginBottom = 2f;
            presetButtons[i] = button;
            presetRow.Add(button);
        }

        section.Add(presetRow);

        ratioErrorBox = new HelpBox("Aspect ratio width and height must be greater than zero.", HelpBoxMessageType.Error);
        ratioErrorBox.style.marginTop = 4f;
        section.Add(ratioErrorBox);

        return section;
    }

    private VisualElement BuildWindowBoundsSection()
    {
        Box section = CreateSection("Window Size Bounds (px)");

        AddPropertyFieldIfPresent(section, minWidthPixelProp, "Min Width", "Minimum game area width in pixels.");
        AddPropertyFieldIfPresent(section, minHeightPixelProp, "Min Height", "Minimum game area height in pixels.");
        AddPropertyFieldIfPresent(section, maxWidthPixelProp, "Max Width", "Maximum game area width in pixels.");
        AddPropertyFieldIfPresent(section, maxHeightPixelProp, "Max Height", "Maximum game area height in pixels.");

        boundsNonPositiveBox = new HelpBox("Window size bounds must be greater than zero.", HelpBoxMessageType.Warning);
        boundsNonPositiveBox.style.marginTop = 4f;
        section.Add(boundsNonPositiveBox);

        widthBoundsInvertedBox = new HelpBox("Min Width is greater than Max Width.", HelpBoxMessageType.Warning);
        widthBoundsInvertedBox.style.marginTop = 2f;
        section.Add(widthBoundsInvertedBox);

        heightBoundsInvertedBox = new HelpBox("Min Height is greater than Max Height.", HelpBoxMessageType.Warning);
        heightBoundsInvertedBox.style.marginTop = 2f;
        section.Add(heightBoundsInvertedBox);

        return section;
    }

    private VisualElement BuildWindowAndFullscreenSection()
    {
        Box section = CreateSection("Window & Fullscreen");
        AddPropertyFieldIfPresent(section, allowFullscreenProp, "Allow Fullscreen", "Allow switching between windowed mode and fullscreen.");
        return section;
    }

    private VisualElement BuildWindowsSection()
    {
        Box section = CreateSection("Windows");

        section.Add(CreatePropertyField(
            win32MaximizeBehaviorProp,
            "Maximize Behavior",
            "Controls what happens when clicking the maximize button on Windows. Window resizing uses Player Settings > Resizable Window."));

        var maximizeNote = new HelpBox(
            "NativeMaximize maximizes normally. EnterFullscreen maps maximize to fullscreen when Allow Fullscreen is enabled. Resizing uses Player Settings > Resizable Window.",
            HelpBoxMessageType.Info);
        maximizeNote.style.marginTop = 4f;
        section.Add(maximizeNote);

        return section;
    }

    private VisualElement BuildMacOSSection()
    {
        Box section = CreateSection("macOS");

        if (allowWindowResizeProp != null)
        {
            section.Add(CreatePropertyField(
                allowWindowResizeProp,
                "Allow Window Resize",
                "Allow resizing the game window on macOS while keeping the target aspect ratio."));

            resizableWarningBox = new HelpBox(
                "Allow Window Resize is enabled, but Player Settings > Resizable Window is disabled.",
                HelpBoxMessageType.Warning);
            resizableWarningBox.style.marginTop = 2f;
            resizableWarningBox.style.marginBottom = 4f;
            section.Add(resizableWarningBox);
        }

        if (HasAnyMacOSLetterboxProperty())
        {
            AddPropertyFieldIfPresent(
                section,
                letterboxOnAspectMismatchProp,
                "Letterbox on Aspect Mismatch",
                "Add pillarbox or letterbox bars in fullscreen on macOS when the display aspect or notch safe area differs.");

            letterboxOptionsGroup = new VisualElement();
            AddPropertyFieldIfPresent(letterboxOptionsGroup, letterboxColorProp, "Letterbox Color", "Color of the fullscreen bars.");
            AddPropertyFieldIfPresent(letterboxOptionsGroup, targetCameraProp, "Target Camera", "Optional camera override when Main Camera is untagged.");
            section.Add(letterboxOptionsGroup);

            var note = new HelpBox(
                "Letterboxing applies in fullscreen on macOS when the display aspect or notch safe area differs from the target ratio.",
                HelpBoxMessageType.Info);
            note.style.marginTop = 4f;
            section.Add(note);
        }

        return section;
    }

    private VisualElement BuildEventsSection()
    {
        Box section = CreateSection(null);

        bool defaultExpanded = HasPersistentListeners(resolutionChangedEventProp) ||
            HasPersistentListeners(viewportRectChangedEventProp) ||
            HasPersistentListeners(fullscreenChangedEventProp) ||
            HasPersistentListeners(aspectRatioChangedEventProp);
        var foldout = new Foldout
        {
            text = "Events",
            value = SessionState.GetBool(EventsFoldoutKey, defaultExpanded)
        };
        foldout.RegisterValueChangedCallback(evt => SessionState.SetBool(EventsFoldoutKey, evt.newValue));

        bool hasPreviousEvent = false;
        hasPreviousEvent = AddEventFieldIfPresent(foldout, resolutionChangedEventProp, hasPreviousEvent, null);
        hasPreviousEvent = AddEventFieldIfPresent(
            foldout,
            viewportRectChangedEventProp,
            hasPreviousEvent,
            "Fires when the normalized rendered viewport rect changes, such as macOS fullscreen letterboxing updates.");
        hasPreviousEvent = AddEventFieldIfPresent(foldout, fullscreenChangedEventProp, hasPreviousEvent, null);
        AddEventFieldIfPresent(foldout, aspectRatioChangedEventProp, hasPreviousEvent, null);

        section.Add(foldout);

        return section;
    }

    private VisualElement BuildPlayModeStatusSection()
    {
        Box section = CreateSection("Play Mode Status");

        screenSizeValueLabel = AddReadoutRow(section, "Screen Size");
        fullscreenValueLabel = AddReadoutRow(section, "Fullscreen");

        if (renderedViewportSizeProperty != null && renderedViewportSizeProperty.PropertyType == typeof(Vector2Int))
        {
            viewportSizeValueLabel = AddReadoutRow(section, "Rendered Viewport");
        }

        if (renderedViewportRectProperty != null && renderedViewportRectProperty.PropertyType == typeof(Rect))
        {
            viewportRectValueLabel = AddReadoutRow(section, "Viewport Rect");
        }

        applyRatioButton = new Button(ApplyCurrentRatioNow)
        {
            text = "Apply Ratio Now",
            tooltip = "Call SetAspectRatio with the current width and height."
        };
        applyRatioButton.style.marginTop = 4f;
        section.Add(applyRatioButton);

        return section;
    }

    private void RefreshDynamicUI()
    {
        if (target == null || serializedObject == null || serializedObject.targetObject == null)
        {
            return;
        }

        serializedObject.Update();

        bool hasRatioProps = aspectRatioWidthProp != null && aspectRatioHeightProp != null;
        bool hasRatioMixed = hasRatioProps &&
            (aspectRatioWidthProp.hasMultipleDifferentValues || aspectRatioHeightProp.hasMultipleDifferentValues);
        bool hasInvalidRatio = hasRatioProps && !hasRatioMixed &&
            (!IsValidPositiveFinite(aspectRatioWidthProp.floatValue) || !IsValidPositiveFinite(aspectRatioHeightProp.floatValue));

        if (ratioValueLabel != null)
        {
            ratioValueLabel.text = FormatRatioReadout(hasRatioMixed, hasInvalidRatio);
        }

        if (presetButtons != null && hasRatioProps)
        {
            float currentWidth = aspectRatioWidthProp.floatValue;
            float currentHeight = aspectRatioHeightProp.floatValue;
            Color activeBorderColor = EditorGUIUtility.isProSkin
                ? new Color(0.35f, 0.62f, 0.96f)
                : new Color(0.15f, 0.42f, 0.80f);

            for (int i = 0; i < presetButtons.Length; i++)
            {
                AspectPreset preset = presets[i];
                bool isActive = !hasRatioMixed && !hasInvalidRatio &&
                    Mathf.Abs(currentWidth - preset.Width) < PresetMatchEpsilon &&
                    Mathf.Abs(currentHeight - preset.Height) < PresetMatchEpsilon;

                Button button = presetButtons[i];
                button.style.unityFontStyleAndWeight = isActive ? FontStyle.Bold : FontStyle.Normal;
                button.style.borderBottomWidth = isActive ? 2f : new StyleFloat(StyleKeyword.Null);
                button.style.borderBottomColor = isActive ? activeBorderColor : new StyleColor(StyleKeyword.Null);
            }
        }

        SetVisible(ratioErrorBox, hasInvalidRatio);
        SetVisible(boundsNonPositiveBox, HasNonPositiveBound());
        SetVisible(widthBoundsInvertedBox, AreBoundsInverted(minWidthPixelProp, maxWidthPixelProp));
        SetVisible(heightBoundsInvertedBox, AreBoundsInverted(minHeightPixelProp, maxHeightPixelProp));

        bool showResizableWarning = allowWindowResizeProp != null &&
            !allowWindowResizeProp.hasMultipleDifferentValues &&
            allowWindowResizeProp.boolValue &&
            !PlayerSettings.resizableWindow;
        SetVisible(resizableWarningBox, showResizableWarning);

        if (letterboxOptionsGroup != null)
        {
            bool disableLetterboxFields = letterboxOnAspectMismatchProp != null &&
                !letterboxOnAspectMismatchProp.hasMultipleDifferentValues &&
                !letterboxOnAspectMismatchProp.boolValue;
            letterboxOptionsGroup.SetEnabled(!disableLetterboxFields);
        }

        UpdateApplyRatioButtonState();
    }

    private void RefreshPlayModeStatus()
    {
        if (!Application.isPlaying || target == null || targets.Length != 1)
        {
            return;
        }

        var controller = (AspectRatioController)target;

        if (screenSizeValueLabel != null)
        {
            screenSizeValueLabel.text = string.Format(CultureInfo.InvariantCulture, "{0} x {1}", Screen.width, Screen.height);
        }

        if (fullscreenValueLabel != null)
        {
            fullscreenValueLabel.text = Screen.fullScreen ? "Yes" : "No";
        }

        if (viewportSizeValueLabel != null && renderedViewportSizeProperty != null)
        {
            var viewportSize = (Vector2Int)renderedViewportSizeProperty.GetValue(controller, null);
            viewportSizeValueLabel.text = string.Format(CultureInfo.InvariantCulture, "{0} x {1}", viewportSize.x, viewportSize.y);
        }

        if (viewportRectValueLabel != null && renderedViewportRectProperty != null)
        {
            var viewportRect = (Rect)renderedViewportRectProperty.GetValue(controller, null);
            viewportRectValueLabel.text = string.Format(
                CultureInfo.InvariantCulture,
                "({0:0.###}, {1:0.###}, {2:0.###}, {3:0.###})",
                viewportRect.x,
                viewportRect.y,
                viewportRect.width,
                viewportRect.height);
        }

        UpdateApplyRatioButtonState();
    }

    private void UpdateApplyRatioButtonState()
    {
        if (applyRatioButton == null)
        {
            return;
        }

        bool canApply = aspectRatioWidthProp != null &&
            aspectRatioHeightProp != null &&
            !aspectRatioWidthProp.hasMultipleDifferentValues &&
            !aspectRatioHeightProp.hasMultipleDifferentValues &&
            IsValidPositiveFinite(aspectRatioWidthProp.floatValue) &&
            IsValidPositiveFinite(aspectRatioHeightProp.floatValue);
        applyRatioButton.SetEnabled(canApply);
    }

    private void ApplyPreset(float width, float height)
    {
        if (aspectRatioWidthProp == null || aspectRatioHeightProp == null)
        {
            return;
        }

        serializedObject.Update();
        aspectRatioWidthProp.floatValue = width;
        aspectRatioHeightProp.floatValue = height;
        serializedObject.ApplyModifiedProperties();
        RefreshDynamicUI();
    }

    private void SwapAspectRatioAcrossTargets()
    {
        serializedObject.ApplyModifiedProperties();

        // Swap per target so multi-selection preserves each object's own ratio in one undo step.
        Undo.IncrementCurrentGroup();
        int undoGroup = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName("Swap Aspect Ratio");

        for (int i = 0; i < targets.Length; i++)
        {
            if (targets[i] == null)
            {
                continue;
            }

            var targetObject = new SerializedObject(targets[i]);
            SerializedProperty widthProp = targetObject.FindProperty("aspectRatioWidth");
            SerializedProperty heightProp = targetObject.FindProperty("aspectRatioHeight");
            if (widthProp == null || heightProp == null)
            {
                continue;
            }

            float previousWidth = widthProp.floatValue;
            widthProp.floatValue = heightProp.floatValue;
            heightProp.floatValue = previousWidth;
            targetObject.ApplyModifiedProperties();
        }

        Undo.CollapseUndoOperations(undoGroup);
        serializedObject.Update();
        RefreshDynamicUI();
    }

    private void ApplyCurrentRatioNow()
    {
        if (!Application.isPlaying || target == null || aspectRatioWidthProp == null || aspectRatioHeightProp == null)
        {
            return;
        }

        serializedObject.ApplyModifiedProperties();
        float width = aspectRatioWidthProp.floatValue;
        float height = aspectRatioHeightProp.floatValue;
        if (!IsValidPositiveFinite(width) || !IsValidPositiveFinite(height))
        {
            return;
        }

        var controller = (AspectRatioController)target;
        controller.SetAspectRatio(width, height, true);
        RefreshPlayModeStatus();
    }

    private bool HasNonPositiveBound()
    {
        return IsNonPositive(minWidthPixelProp) ||
            IsNonPositive(minHeightPixelProp) ||
            IsNonPositive(maxWidthPixelProp) ||
            IsNonPositive(maxHeightPixelProp);
    }

    private static bool IsNonPositive(SerializedProperty prop)
    {
        return prop != null && !prop.hasMultipleDifferentValues && prop.intValue <= 0;
    }

    private static bool AreBoundsInverted(SerializedProperty minProp, SerializedProperty maxProp)
    {
        return minProp != null &&
            maxProp != null &&
            !minProp.hasMultipleDifferentValues &&
            !maxProp.hasMultipleDifferentValues &&
            minProp.intValue > maxProp.intValue;
    }

    private string FormatRatioReadout(bool hasRatioMixed, bool hasInvalidRatio)
    {
        if (hasRatioMixed)
        {
            return "--";
        }

        if (hasInvalidRatio)
        {
            return "Invalid";
        }

        float w = aspectRatioWidthProp.floatValue;
        float h = aspectRatioHeightProp.floatValue;
        string decimalRatio = string.Format(CultureInfo.InvariantCulture, "{0:0.00}:1", w / h);

        if (IsFractionInteger(w) && IsFractionInteger(h))
        {
            long intW = (long)Mathf.Round(w);
            long intH = (long)Mathf.Round(h);
            long divisor = GreatestCommonDivisor(intW, intH);
            return string.Format(CultureInfo.InvariantCulture, "{0} ({1}:{2})", decimalRatio, intW / divisor, intH / divisor);
        }

        return decimalRatio;
    }

    private static Box CreateSection(string title)
    {
        var box = new Box();
        box.style.marginBottom = 6f;
        box.style.paddingLeft = 8f;
        box.style.paddingRight = 8f;
        box.style.paddingTop = 6f;
        box.style.paddingBottom = 6f;

        if (!string.IsNullOrEmpty(title))
        {
            var header = new Label(title);
            header.style.unityFontStyleAndWeight = FontStyle.Bold;
            header.style.marginBottom = 4f;
            box.Add(header);
        }

        return box;
    }

    private static PropertyField CreatePropertyField(SerializedProperty prop, string label, string tooltip)
    {
        var field = new PropertyField(prop, label)
        {
            tooltip = tooltip
        };
        field.AddToClassList(AlignedFieldUssClassName);
        return field;
    }

    private static void AddPropertyFieldIfPresent(VisualElement container, SerializedProperty prop, string label, string tooltip)
    {
        if (prop != null)
        {
            container.Add(CreatePropertyField(prop, label, tooltip));
        }
    }

    private static Label AddReadoutRow(VisualElement container, string label)
    {
        var row = new VisualElement();
        row.style.flexDirection = FlexDirection.Row;
        row.style.alignItems = Align.Center;
        row.style.marginBottom = 2f;

        var title = new Label(label);
        title.style.minWidth = 120f;
        title.style.marginLeft = 3f;
        row.Add(title);

        var value = new Label();
        value.style.flexGrow = 1f;
        row.Add(value);

        container.Add(row);
        return value;
    }

    private static void SetVisible(VisualElement element, bool visible)
    {
        if (element != null)
        {
            element.style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;
        }
    }

    private static bool IsFractionInteger(float value)
    {
        return value >= 1f && value <= MaxIntegerForFraction && Mathf.Abs(value - Mathf.Round(value)) < IntegerEpsilon;
    }

    private static long GreatestCommonDivisor(long a, long b)
    {
        while (b != 0)
        {
            long temp = a % b;
            a = b;
            b = temp;
        }

        return a > 0 ? a : 1;
    }

    private static bool IsValidPositiveFinite(float value)
    {
        return value > 0f && !float.IsNaN(value) && !float.IsInfinity(value);
    }

    private bool HasAnyMacOSProperty()
    {
        return allowWindowResizeProp != null || HasAnyMacOSLetterboxProperty();
    }

    private bool HasAnyMacOSLetterboxProperty()
    {
        return letterboxOnAspectMismatchProp != null || letterboxColorProp != null || targetCameraProp != null;
    }

    private bool HasAnyEventProperty()
    {
        return resolutionChangedEventProp != null ||
            viewportRectChangedEventProp != null ||
            fullscreenChangedEventProp != null ||
            aspectRatioChangedEventProp != null;
    }

    private static bool AddEventFieldIfPresent(VisualElement container, SerializedProperty prop, bool addTopMargin, string tooltip)
    {
        if (prop == null)
        {
            return addTopMargin;
        }

        // Let UnityEventDrawer append parameter types so labels are not duplicated.
        var field = new PropertyField(prop);
        if (!string.IsNullOrEmpty(tooltip))
        {
            field.tooltip = tooltip;
        }

        if (addTopMargin)
        {
            field.style.marginTop = 4f;
        }

        container.Add(field);
        return true;
    }

    private static bool HasPersistentListeners(SerializedProperty eventProp)
    {
        if (eventProp == null)
        {
            return false;
        }

        SerializedProperty callsProp = eventProp.FindPropertyRelative("m_PersistentCalls.m_Calls");
        return callsProp != null && callsProp.arraySize > 0;
    }
}
#endif
