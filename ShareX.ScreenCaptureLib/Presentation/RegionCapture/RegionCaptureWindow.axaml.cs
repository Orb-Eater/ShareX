#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

#nullable enable

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.VisualTree;
using ShareX.AvaloniaUI.Input;
using ShareX.AvaloniaUI.Integration;
using ShareX.AvaloniaUI.Theming;
using ShareX.HelpersLib;
using ShareX.ImageEditor.Core.Annotations;
using ShareX.ImageEditor.Integration;
using ShareX.ImageEditor.Presentation.Controls;
using ShareX.ImageEditor.Presentation.ViewModels;
using ShareX.ImageEditor.Presentation.Views;
using SkiaSharp;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AvaloniaCanvas = Avalonia.Controls.Canvas;
using DrawingColor = System.Drawing.Color;
using DrawingPoint = System.Drawing.Point;
using DrawingRectangle = System.Drawing.Rectangle;

namespace ShareX.ScreenCaptureLib.Presentation.RegionCapture;

public partial class RegionCaptureWindow : Window
{
    private static long _nextSessionGeneration;

    private TaskCompletionSource<AvaloniaRegionCaptureResult?> _completionSource =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _sessionGeneration = Interlocked.Increment(ref _nextSessionGeneration);

    private AvaloniaRegionCaptureRequest? _request;
    private AvaloniaRegionCaptureResult? _pendingResult;

    /// <summary>When true, normal completion/cancel hides and parks this window for instant reuse.</summary>
    internal bool AllowReuse { get; set; }
    internal bool HasOpenedOnce { get; private set; }
    internal bool HasVerifiedFullDesktopSession { get; private set; }
    internal bool IsDisposed => _disposed;
    internal bool IsParkedForReuse { get; private set; }
    internal bool WasTrimmedForIdle { get; private set; }
    internal bool IsInternalMaintenanceShow { get; private set; }
    /// <summary>A cloaked window would open invisible, so it must never be reused for a real capture.</summary>
    internal bool IsCloakedForRehearsal => _cloakedForRehearsal;
    private DrawingRectangle _appliedScreenBounds;

    /// <summary>How the capture ended, for the log. Stays at its default when the window was closed from outside.</summary>
    internal string EndReason { get; private set; } = "the window was closed";
    private DxgiGpuDesktopSnapshot? _gpuSnapshot;
    private DxgiAngleSurfaceSource? _gpuSurfaceSource;
    private SKBitmap? _pendingCursorBitmap;
    private DrawingPoint _pendingCursorPosition;
    private WriteableBitmap? _cursorOverlayBitmap;
    private Image _capturedCursorImage = null!;
    private bool _cursorPromotedToAnnotation;
    private bool _clipCursorEnabled;
    private bool _windowDeactivated;
    private IntPtr _cursorClipHandle;
    private long _cursorClipGeneration;
    private List<DxgiPreviewResource>? _initialGpuReplacementResources;
    private bool _requiresReplacementGpuPreviewForRetry;
    private long _compositorRenderedTimestamp;
    private bool _allowNativeClose;
    private bool _retireAndCloseStarted;
    private bool _disposed;
    private EditorView _editorWorkspace = null!;
    private MainViewModel? _viewModel;
    private ImageEditorOptions? _boundEditorOptions;
    private bool _boundEnableAnnotations;
    private string? _boundToolbarSignature;
    private Grid _regionInputSurface = null!;
    private RegionSelectionOverlay _regionOverlay = null!;
    private AvaloniaCanvas _regionResizeNodeCanvas = null!;
    private LayoutTransformControl _regionTransform = null!;
    private Grid _captureToolbar = null!;
    private LayoutTransformControl _captureToolbarScale = null!;
    private const int ToolbarButtonSizeWheelStep = 4;
    private double _captureToolbarScaleFactor = 1;
    // See GetMonitorScaleFactor: corrects the toolbar for the scaling of the monitor it is on.
    private double _captureToolbarMonitorScale = 1;
    private double _appliedCaptureToolbarScale = 1;
    private AnnotationToolbar _annotationToolbar = null!;
    private StackPanel _magnifierPanel = null!;
    private Grid _magnifierView = null!;
    private Image _magnifierImage = null!;
    private MagnifierPixelGrid _magnifierPixelGrid = null!;
    private Border _pointerInfoPanel = null!;
    private TextBlock _pointerInfoText = null!;
    private Border _selectionInfoPanel = null!;
    private TextBlock _selectionInfoText = null!;
    private WriteableBitmap? _magnifierBitmap;
    private Control _magCircleOuter = null!;
    private Control _magCircleInner = null!;
    private Control _magSquareOuter = null!;
    private Control _magSquareInner = null!;
    private Grid _magContentGrid = null!;
    private int _appliedMagnifierSize = -1;
    private bool _appliedMagnifierSquare;
    private bool _hostToolbarInDefaultRectangleState;
    private DxgiAngleSurfaceSource? _deferredParkGpuSource;
    private DxgiGpuDesktopSnapshot? _deferredParkGpuSnapshot;
    private Task? _inFlightAsyncParkCleanup;
    private List<DxgiPreviewResource>? _deferredParkReplacements;
    private SKBitmap? _deferredParkScreenshot;
    private int _deferredParkNeedsWorkspaceReset;
    private int _deferredParkTicket;

    internal bool HasDeferredParkCleanup =>
        Volatile.Read(ref _deferredParkNeedsWorkspaceReset) != 0 ||
        Volatile.Read(ref _deferredParkScreenshot) != null ||
        Volatile.Read(ref _deferredParkReplacements) != null ||
        Volatile.Read(ref _deferredParkGpuSource) != null ||
        Volatile.Read(ref _deferredParkGpuSnapshot) != null;
    private IReadOnlyList<SimpleWindowInfo> _windows = Array.Empty<SimpleWindowInfo>();
    private readonly Dictionary<SelectionResizeNodeKind, Border> _regionResizeNodes = [];
    // Regions already added in multi region mode. The region being drawn or edited is the overlay selection.
    private readonly List<CaptureRegion> _regions = [];
    private SimpleWindowInfo? _hoverCandidate;
    private SimpleWindowInfo? _selectedCandidate;
    private RegionInteraction _interaction;
    private SelectionResizeNodeKind? _resizeNode;
    private Point _pressPoint;
    private Point _lastPointerPoint;
    private Point _lastCreationPoint;
    private CaptureRegion _interactionStartRegion;
    // The shape the region tool selects. Ellipse and freehand regions are hidden toolbar items by default.
    private RegionShape _regionShape = RegionShape.Rectangle;
    // Points of the freehand region being drawn; frozen into the selection when the button is released.
    private List<Point>? _freehandPoints;
    // True while Shift draws a straight edge in the freehand region, as in ShareX 21.
    private bool _isFreehandStraightLine;
    private readonly TranslateTransform _magnifierTransform = new();
    private readonly ScaleTransform _magnifierScale = new();
    private readonly ScaleTransform _selectionInfoScale = new();
    // Scaling of the monitor the custom cursors were last created for.
    private double _cursorScaling = 1;
    private double _captureToolbarCenterX = double.NaN;
    private double _captureToolbarTop = double.NaN;
    private Size _positionedCaptureToolbarSize;
    private Size _positionedCaptureToolbarClientSize;
    private bool _draggingCaptureToolbar;
    private Point _captureToolbarDragOffset;
    // Until the user interacts with the capture, the toolbar follows the pointer to whichever monitor it is on.
    private bool _captureToolbarFollowsPointer = true;
    private PixelRect _captureToolbarScreenBounds;
    private int _imageWidth;
    private int _imageHeight;
    private bool _regionToolActive = true;
    // Scrolling the magnifier away only hides it for this capture and never changes the saved setting.
    private bool _magnifierHiddenByWheel;
    private bool _keyboardInputEnabled;
    // Keys already down when the overlay became interactive (the hotkey's own keys): their key repeats and releases are
    // not overlay actions, so they are ignored until each is released. Keys pressed after that work at once.
    private readonly HashSet<Key> _keysHeldAtOpen = [];
    private bool _suppressNextEscapeKeyUp;
    private bool _pendingEscapeCancel;
    private bool _isMovingSelectionDuringCreation;
    private bool _wasControlHeldDuringCreation;
    private bool _suppressNextRightButtonReleaseAction;
    private bool _annotationMiddleButtonPressed;
    private bool _annotationRightButtonPressed;
    private bool _workspaceOwnsScreenshot;
    private bool _workspacePrepared;
    private bool _closing;
    private Exception? _startupException;
    private double _appliedPixelScaling;
    private bool _canRetryGeometryMismatch;
    private uint _expectedAnchorDpi;
    private bool _hasExpectedAnchorDpi;
    private IntPtr _anchoredHandle;
    private bool _geometryVerified;
    private bool _geometryRejected;
    private bool _retryRequested;
    private bool _preserveRequestResourcesForRetry;
    // True from the moment a start-up rehearsal cloaked this window until it is hidden and uncloaked again.
    private bool _cloakedForRehearsal;
    private bool _rehearsalGuardsAdded;
    private const uint WsExNoActivate = 0x08000000;
    private const uint WmMouseActivate = 0x0021;
    private const uint WmNcHitTest = 0x0084;
    private const int MouseActivateNoActivate = 3;
    private static readonly IntPtr HitTestTransparent = new(-1);

    internal bool GeometryRetryRequested => _retryRequested;
    internal bool PreservedRequestResourcesForRetry => _preserveRequestResourcesForRetry;
    internal bool RequiresReplacementGpuPreviewForRetry =>
        _requiresReplacementGpuPreviewForRetry || _gpuSurfaceSource is { HasEverBoundPreviewTiles: true };
    internal bool IsGeometryVerified => _geometryVerified;
    internal bool IsGeometryRejected => _geometryRejected;
    internal bool IsDisposedOrClosingForEscapeHook => _closing || _disposed || _geometryRejected;
    private bool IsGeometryInputAllowed => _geometryVerified && !_geometryRejected && !_closing && !_disposed && !_pendingEscapeCancel &&
                                           !_cloakedForRehearsal;

    public RegionCaptureWindow()
    {
        RequestedThemeVariant = ThemeManager.GetCurrentTheme();
        AvaloniaXamlLoader.Load(this);
        if (SimHarnessGuard.IsActive)
        {
            SimHarnessGuard.ApplyCloakedWindowGuards(this);
        }
        else
        {
#if !DEBUG
            Topmost = true;
#endif
        }
        ResolveControls();
        AddHandler(PointerPressedEvent, OnCaptureHostPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnCaptureHostPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnCaptureHostPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerWheelChangedEvent, OnCaptureHostPointerWheelChanged, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnCaptureHostKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyUpEvent, OnCaptureHostKeyUpTunnel, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyUpEvent, OnCaptureHostKeyUpBubble, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(TextInputEvent, OnCaptureHostTextInput, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(GotFocusEvent, OnCaptureHostFocusChanged, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(LostFocusEvent, OnCaptureHostFocusChanged, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    public RegionCaptureWindow(AvaloniaRegionCaptureRequest request) : this(request, canRetryGeometryMismatch: false, null)
    {
    }

    internal RegionCaptureWindow(AvaloniaRegionCaptureRequest request, bool canRetryGeometryMismatch,
        List<DxgiPreviewResource>? initialGpuReplacementResources = null) : this()
    {
        _request = request ?? throw new ArgumentNullException(nameof(request));
        _canRetryGeometryMismatch = canRetryGeometryMismatch;
        _initialGpuReplacementResources = initialGpuReplacementResources;
        request.Diagnostics?.RecordXamlLoadEnd();
        _gpuSnapshot = request.GpuSnapshot;
        _pendingCursorBitmap = request.CursorBitmap;
        _pendingCursorPosition = request.CursorPosition;
        _imageWidth = Math.Max(1, request.ScreenBounds.Width);
        _imageHeight = Math.Max(1, request.ScreenBounds.Height);
        _clipCursorEnabled = request.RegionCaptureOptions.ActiveMonitorMode && !request.Prewarm;
        IsInternalMaintenanceShow = request.Prewarm;
        Activated += OnWindowActivated;
        Deactivated += OnWindowDeactivated;
        InitializeCaptureWorkspace();
        request.Diagnostics?.RecordInitializeWorkspaceEnd();
        Opened += OnOpened;
    }

    internal void CompleteDeferredParkCleanup(bool uiThreadAvailable = true, bool waitForTeardown = false)
    {
        Interlocked.Increment(ref _deferredParkTicket);
        if (uiThreadAvailable && Interlocked.Exchange(ref _deferredParkNeedsWorkspaceReset, 0) != 0)
        {
            if (!_disposed)
            {
                try
                {
                    _editorWorkspace.ResetWorkspaceForReuse();
                }
                catch (Exception ex)
                {
                    DebugHelper.WriteException(ex, "Deferred workspace reset failed.");
                }
            }
        }

        Interlocked.Exchange(ref _deferredParkScreenshot, null)?.Dispose();
        DxgiAngleSurfaceSource.DisposePreviewResources(Interlocked.Exchange(ref _deferredParkReplacements, null));
        DxgiAngleSurfaceSource? gpuSource = Interlocked.Exchange(ref _deferredParkGpuSource, null);
        DxgiGpuDesktopSnapshot? gpuSnapshot = Interlocked.Exchange(ref _deferredParkGpuSnapshot, null);
        if (gpuSource != null)
        {
            if (uiThreadAvailable && !waitForTeardown)
            {
                Task cleanupTask = gpuSource.DisposeAsyncAndReleaseSnapshot(gpuSnapshot);
                if (!cleanupTask.IsCompleted)
                {
                    Task? prior = Interlocked.Exchange(ref _inFlightAsyncParkCleanup, null);
                    Task combined = (prior != null && !prior.IsCompleted)
                        ? Task.WhenAll(prior, cleanupTask)
                        : cleanupTask;
                    Interlocked.Exchange(ref _inFlightAsyncParkCleanup, combined);
                }
            }
            else
            {
                gpuSource.Dispose();
                gpuSnapshot?.Dispose();
            }
        }
        else
        {
            gpuSnapshot?.Dispose();
        }

        if (waitForTeardown)
        {
            Task? inFlight = Interlocked.Exchange(ref _inFlightAsyncParkCleanup, null);
            DxgiAngleSurfaceSource.WaitForAsyncParkCleanup(inFlight, uiThreadAvailable);
        }
    }

    /// <summary>
    /// Pre-resizes a parked idle-trimmed (1x1) hidden window back to the incoming capture's physical bounds
    /// while DXGI acquisition runs concurrently on a background thread.
    /// </summary>
    internal void PreResizeFromIdleTrim(DrawingRectangle bounds)
    {
        CompleteDeferredParkCleanup();
        if (_disposed || !HasOpenedOnce || !HasVerifiedFullDesktopSession || IsVisible ||
            _request != null || !IsParkedForReuse || !WasTrimmedForIdle || IsInternalMaintenanceShow)
        {
            return;
        }

        try
        {
            if (SimHarnessGuard.IsActive)
            {
                Topmost = false;
                ShowActivated = false;
            }
            else
            {
#if !DEBUG
                Topmost = true;
#endif
                ShowActivated = true;
            }
            double scaling = GetRenderScaling();
            Width = bounds.Width / scaling;
            Height = bounds.Height / scaling;
            Helpers.EnsureWindowPosition(this, bounds.X, bounds.Y);
            _appliedScreenBounds = bounds;
            WasTrimmedForIdle = false;
        }
        catch
        {
        }
    }

    /// <summary>
    /// Rebinds a parked hidden window to a fresh capture request without recreating XAML, EditorView, or HWND/swapchain.
    /// </summary>
    internal void RebindForReuse(AvaloniaRegionCaptureRequest request, bool canRetryGeometryMismatch)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_disposed || !HasOpenedOnce)
        {
            throw new InvalidOperationException("Cannot rebind an unopened or disposed RegionCaptureWindow.");
        }

        CompleteDeferredParkCleanup();
        Avalonia.Styling.ThemeVariant currentTheme = ThemeManager.GetCurrentTheme();
        if (RequestedThemeVariant != currentTheme)
        {
            RequestedThemeVariant = currentTheme;
        }
        _request = request;
        _canRetryGeometryMismatch = canRetryGeometryMismatch;
        _initialGpuReplacementResources = null;
        _completionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Increment(ref _sessionGeneration);
        _pendingResult = null;
        _startupException = null;
        EndReason = "the window was closed";
        _closing = false;
        _geometryVerified = false;
        _geometryRejected = false;
        _retryRequested = false;
        _preserveRequestResourcesForRetry = false;
        _requiresReplacementGpuPreviewForRetry = false;
        _retireAndCloseStarted = false;
        _keyboardInputEnabled = false;
        _keysHeldAtOpen.Clear();
        _suppressNextEscapeKeyUp = false;
        _pendingEscapeCancel = false;
        _compositorRenderedTimestamp = 0;
        _workspaceOwnsScreenshot = false;
        _workspacePrepared = false;
        _cursorPromotedToAnnotation = false;
        _windowDeactivated = false;
        IsParkedForReuse = false;
        IsInternalMaintenanceShow = false;

        _gpuSnapshot = request.GpuSnapshot;
        _gpuSurfaceSource = null;
        _pendingCursorBitmap = request.CursorBitmap;
        _pendingCursorPosition = request.CursorPosition;
        _imageWidth = Math.Max(1, request.ScreenBounds.Width);
        _imageHeight = Math.Max(1, request.ScreenBounds.Height);
        _clipCursorEnabled = request.RegionCaptureOptions.ActiveMonitorMode && !request.Prewarm;

        _windows = Array.Empty<SimpleWindowInfo>();
        _regions.Clear();
        _hoverCandidate = null;
        _selectedCandidate = null;
        _interaction = RegionInteraction.None;
        _resizeNode = null;
        _regionShape = RegionShape.Rectangle;
        _freehandPoints = null;
        _isFreehandStraightLine = false;
        _isMovingSelectionDuringCreation = false;
        _wasControlHeldDuringCreation = false;
        _suppressNextRightButtonReleaseAction = false;
        _annotationMiddleButtonPressed = false;
        _annotationRightButtonPressed = false;
        _draggingCaptureToolbar = false;
        _captureToolbarCenterX = double.NaN;
        _captureToolbarTop = double.NaN;
        _positionedCaptureToolbarSize = default;
        _positionedCaptureToolbarClientSize = default;
        _captureToolbarFollowsPointer = true;
        _regionToolActive = true;
        _magnifierHiddenByWheel = false;

        if (_regionInputSurface.Width != _imageWidth) _regionInputSurface.Width = _imageWidth;
        if (_regionInputSurface.Height != _imageHeight) _regionInputSurface.Height = _imageHeight;
        if (!_regionInputSurface.IsVisible) _regionInputSurface.IsVisible = true;
        if (!_regionInputSurface.IsHitTestVisible) _regionInputSurface.IsHitTestVisible = true;
        Cursor crosshairCursor = CursorAssetLoader.GetCrosshairCursor(_cursorScaling);
        if (!ReferenceEquals(_regionInputSurface.Cursor, crosshairCursor))
        {
            _regionInputSurface.Cursor = crosshairCursor;
        }
        if (!_regionOverlay.IsVisible) _regionOverlay.IsVisible = true;
        if (_regionOverlay.Regions.Count > 0) _regionOverlay.Regions = [];
        _regionOverlay.Selection = default;
        _regionOverlay.HoverRectangle = default;
        if (_regionOverlay.HoverShape != RegionShape.Rectangle) _regionOverlay.HoverShape = RegionShape.Rectangle;
        if (_regionOverlay.IsSelectionPending) _regionOverlay.IsSelectionPending = false;
        if (_regionOverlay.ShowHoverWithSelection) _regionOverlay.ShowHoverWithSelection = false;
        byte wantedDimAlpha = GetDimAlpha(request.RegionCaptureOptions);
        if (_regionOverlay.DimAlpha != wantedDimAlpha) _regionOverlay.DimAlpha = wantedDimAlpha;
        if (_regionOverlay.DimAllExceptSelection != request.RegionCaptureOptions.DimAllExceptSelection)
        {
            _regionOverlay.DimAllExceptSelection = request.RegionCaptureOptions.DimAllExceptSelection;
        }
        if (_regionOverlay.ShowCenterCrosshair != request.RegionCaptureOptions.ShowCenterCrosshair)
        {
            _regionOverlay.ShowCenterCrosshair = request.RegionCaptureOptions.ShowCenterCrosshair;
        }
        if (_regionOverlay.ShowCursorCrosshair != request.RegionCaptureOptions.ShowScreenCrosshair)
        {
            _regionOverlay.ShowCursorCrosshair = request.RegionCaptureOptions.ShowScreenCrosshair;
        }
        if (_regionResizeNodeCanvas.IsVisible) _regionResizeNodeCanvas.IsVisible = false;
        if (_selectionInfoPanel.IsVisible) _selectionInfoPanel.IsVisible = false;
        if (_captureToolbar.Classes.Contains("hidden")) _captureToolbar.Classes.Set("hidden", false);

        if (_annotationToolbar.ShowToolOptions) _annotationToolbar.ShowToolOptions = false;
        if (_annotationToolbar.IsVisible != request.EnableAnnotations) _annotationToolbar.IsVisible = request.EnableAnnotations;
        bool compactToolbar = request.RegionCaptureOptions.CompactToolbar;
        if (_annotationToolbar.IsCompact != compactToolbar)
        {
            _annotationToolbar.IsCompact = compactToolbar;
            _annotationToolbar.MainToolbarCornerRadius = compactToolbar ? new CornerRadius(3) : new CornerRadius(6);
        }

        bool showMag = IsMagnifierShown;
        if (_magnifierView.IsVisible != showMag) _magnifierView.IsVisible = showMag;
        ApplyMagnifierShape();
        bool showInfo = request.RegionCaptureOptions.ShowInfo;
        if (_pointerInfoPanel.IsVisible != showInfo) _pointerInfoPanel.IsVisible = showInfo;
        bool showMagPanel = showMag || showInfo;
        if (_magnifierPanel.IsVisible != showMagPanel) _magnifierPanel.IsVisible = showMagPanel;

        bool viewModelRecreated = _viewModel == null;
        if (viewModelRecreated)
        {
            _boundEditorOptions = request.ImageEditorOptions;
            _viewModel = new MainViewModel(request.ImageEditorOptions)
            {
                WorkspaceCopyImageAsync = CopyWorkspaceImageAsync,
                ShowFileMenu = false,
                ShowTaskButtons = false,
                ShowBottomToolbar = false,
                ShowToolbars = false,
                ShowStartScreen = false,
                UseContinueWorkflow = false,
                AllowAutoExpandCanvas = false
            };
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.ToolSelectionRequested += OnAnnotationToolSelected;
            _viewModel.HostToolbarItemRequested += OnHostToolbarItemRequested;
            _editorWorkspace.DataContext = _viewModel;
            _annotationToolbar.DataContext = _viewModel.ToolbarAdapter;
            _editorWorkspace.AttachHostAnnotationToolbar(_annotationToolbar);
            double scaling = GetRenderScaling();
            _viewModel.DpiScale = scaling;
            _viewModel.Zoom = 1;
            _hostToolbarInDefaultRectangleState = false;
        }
        else
        {
            if (!ReferenceEquals(_boundEditorOptions, request.ImageEditorOptions))
            {
                _boundEditorOptions = request.ImageEditorOptions;
                _viewModel!.RebindOptions(request.ImageEditorOptions, hostOwnsToolbarItems: true);
            }
            double scaling = GetRenderScaling();
            if (_viewModel!.DpiScale != scaling) _viewModel.DpiScale = scaling;
            if (_viewModel.Zoom != 1) _viewModel.Zoom = 1;
        }

        string toolbarSig = BuildToolbarSignature(request.EnableAnnotations, request.RegionCaptureOptions.ToolbarItems);
        bool toolbarChanged = viewModelRecreated || _boundEnableAnnotations != request.EnableAnnotations ||
            !string.Equals(_boundToolbarSignature, toolbarSig, StringComparison.Ordinal);
        if (toolbarChanged)
        {
            _boundEnableAnnotations = request.EnableAnnotations;
            _boundToolbarSignature = toolbarSig;
            _viewModel!.SetHostToolbarItems(request.EnableAnnotations
                ? RegionCaptureToolbar.CreateItems(request.RegionCaptureOptions.ToolbarItems)
                : []);
            _hostToolbarInDefaultRectangleState = false;
        }
        if (!_hostToolbarInDefaultRectangleState)
        {
            _viewModel!.SetActiveHostToolbarItem(RegionCaptureToolbar.GetItemId(_regionShape));
            _viewModel.SetHostToolbarToolsActive(false);
            _hostToolbarInDefaultRectangleState = _regionShape == RegionShape.Rectangle;
        }

        request.Diagnostics?.RecordXamlLoadEnd();
        request.Diagnostics?.RecordInitializeWorkspaceEnd();
    }

    public Task<AvaloniaRegionCaptureResult?> CaptureAsync()
    {
        if (_request == null)
        {
            throw new InvalidOperationException("A capture request is required.");
        }

        bool isWarmReuse = HasOpenedOnce;
        if (!isWarmReuse)
        {
            ConfigureInitialPixelBounds();
        }
        else if (WasTrimmedForIdle || _appliedScreenBounds != _request.ScreenBounds)
        {
            if (SimHarnessGuard.IsActive)
            {
                Topmost = false;
                ShowActivated = false;
            }
            else
            {
#if !DEBUG
                Topmost = !_request.Prewarm;
#endif
                ShowActivated = !_request.Prewarm;
            }
            ApplyPixelSize();
            Helpers.EnsureWindowPosition(this, _request.ScreenBounds.X, _request.ScreenBounds.Y);
            _appliedScreenBounds = _request.ScreenBounds;
            WasTrimmedForIdle = false;
        }
        else if (!SimHarnessGuard.IsActive)
        {
#if !DEBUG
            if (!Topmost && !_request.Prewarm) Topmost = true;
#endif
            if (!ShowActivated && !_request.Prewarm) ShowActivated = true;
        }

        try
        {
            PrepareWorkspace();
        }
        catch (Exception ex)
        {
            // Close so OnClosed releases the workspace and bitmaps and completes the task with this exception.
            _startupException = ex;
            AllowReuse = false;
            _allowNativeClose = true;
            try
            {
                Close();
            }
            finally
            {
                if (!_disposed)
                {
                    CleanupOwnedResourcesOnClose();
                }
            }
            return _completionSource.Task;
        }

        if (SimHarnessGuard.IsActive)
        {
            IntPtr preShowHandle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (preShowHandle == IntPtr.Zero || !SimHarnessGuard.ApplyCloakedWindowGuards(this))
            {
                _startupException = new InvalidOperationException("SimHarnessGuard failed to cloak RegionCaptureWindow prior to Show().");
                AllowReuse = false;
                _allowNativeClose = true;
                try { Close(); }
                finally
                {
                    if (!_disposed) CleanupOwnedResourcesOnClose();
                }
                return _completionSource.Task;
            }
        }

        _request.Diagnostics?.RecordShowStart();
        Show();
        if (isWarmReuse)
        {
            SkipRedundantShowPaint();
        }
        _request.Diagnostics?.RecordShowReturn();

        if (_request.Diagnostics != null && !_geometryRejected && !_disposed)
        {
            try
            {
                long attemptGeneration = Volatile.Read(ref _sessionGeneration);
                Task? rendered = ElementComposition.GetElementVisual(this)?.Compositor.RequestCompositionBatchCommitAsync().Rendered;
                if (rendered != null)
                {
                    _ = rendered.ContinueWith(_ =>
                    {
                        long ts = System.Diagnostics.Stopwatch.GetTimestamp();
                        Avalonia.Threading.Dispatcher.UIThread.Post(() => OnCompositorRendered(attemptGeneration, ts));
                    }, TaskScheduler.Default);
                }
            }
            catch
            {
            }
        }

        if (isWarmReuse)
        {
            _ = OnSessionShownAsync(isWarmReuse: true);
        }

        return _completionSource.Task;
    }

    /// <summary>
    /// Show() leaves the whole window in the update region, so Windows sends WM_PAINT next. Avalonia answers that with
    /// an immediate render that holds the UI thread until the render thread has drawn the frame already in flight plus
    /// one more (about 3 ms at 5385x2520), although the batch Show() committed is the first frame anyway: the overlay's
    /// content is a composition swapchain, nothing is painted through WM_PAINT. Validating the window drops that
    /// redundant paint, so input, the magnifier and the HUD are handled as soon as the overlay appears. Only on the
    /// warm reuse path: a window's very first show keeps Avalonia's default handling.
    /// </summary>
    private void SkipRedundantShowPaint()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        IntPtr handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle != IntPtr.Zero)
        {
            ValidateRect(handle, IntPtr.Zero);
        }
    }

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool ValidateRect(IntPtr hWnd, IntPtr lpRect);

    private void OnCompositorRendered(long attemptGeneration, long timestamp)
    {
        if (_geometryRejected || _preserveRequestResourcesForRetry || _disposed ||
            attemptGeneration != Volatile.Read(ref _sessionGeneration))
        {
            return;
        }

        if (_compositorRenderedTimestamp == 0)
        {
            _compositorRenderedTimestamp = timestamp;
        }

        if (_geometryVerified)
        {
            _request?.Diagnostics?.RecordCompositorRendered(_compositorRenderedTimestamp);
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_allowNativeClose)
        {
            DxgiAngleSurfaceSource? gpuSource = _gpuSurfaceSource;
            gpuSource?.BeginRetirement();
            if (gpuSource is { HasActiveGpuBindings: true })
            {
                e.Cancel = true;
                if (!_closing)
                {
                    CancelCapture("the window was closed");
                }
                else
                {
                    BeginRetireAndClose();
                }
                return;
            }
        }

        base.OnClosing(e);
    }

    internal void ForceCloseForShutdown()
    {
        if (_disposed) return;
        CompleteDeferredParkCleanup(waitForTeardown: true);
        _closing = true;
        RegionCaptureIntegration.NotifyWindowClosing(this, triggeredByEscape: false);
        _pendingResult?.Image.Dispose();
        _pendingResult = null;
        _retryRequested = false;
        _preserveRequestResourcesForRetry = false;
        ReleaseCursorClip();
        _allowNativeClose = true;
        try
        {
            Close();
        }
        finally
        {
            // If Close() was called before the window was ever shown or threw, clean up deterministically.
            if (!_disposed)
            {
                CleanupOwnedResourcesOnClose();
            }
        }
    }

    internal void ForceRetireGpuResourcesOffThread()
    {
        CompleteDeferredParkCleanup(uiThreadAvailable: false);
        try { DxgiAngleSurfaceSource.DisposePreviewResources(Interlocked.Exchange(ref _initialGpuReplacementResources, null)); } catch { }
        try { Interlocked.Exchange(ref _gpuSurfaceSource, null)?.Dispose(); } catch { }
        try { Interlocked.Exchange(ref _gpuSnapshot, null)?.Dispose(); } catch { }
    }

    private void CleanupOwnedResourcesOnClose()
    {
        if (_disposed) return;
        CompleteDeferredParkCleanup(waitForTeardown: true);
        Exception? closeException = _startupException;
        _disposed = true;
        _closing = true;

        try
        {
            ReleaseCursorClip();
            if (_anchoredHandle != IntPtr.Zero)
            {
                WindowGeometryLog.DetachAndFreeze(_anchoredHandle);
            }
            Opened -= OnOpened;
            Activated -= OnWindowActivated;
            Deactivated -= OnWindowDeactivated;
            RemoveHandler(GotFocusEvent, OnCaptureHostFocusChanged);
            RemoveHandler(LostFocusEvent, OnCaptureHostFocusChanged);
            _suppressNextEscapeKeyUp = false;
            _pendingEscapeCancel = false;

            ClearDeferredCursorVisual(disposeBitmap: true);
            if (!_preserveRequestResourcesForRetry)
            {
                _pendingCursorBitmap?.Dispose();
            }
            _pendingCursorBitmap = null;

            ClearMagnifierBitmap();
            _captureToolbar.LayoutUpdated -= OnCaptureToolbarLayoutUpdated;
            _editorWorkspace.DetachHostAnnotationToolbar(_annotationToolbar);

            if (_viewModel != null)
            {
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
                _viewModel.ToolSelectionRequested -= OnAnnotationToolSelected;
                _viewModel.HostToolbarItemRequested -= OnHostToolbarItemRequested;
            }

            if (_workspacePrepared)
            {
                if (_preserveRequestResourcesForRetry && _workspaceOwnsScreenshot)
                {
                    // Preserve the frozen CPU screenshot on _request for the single freshly anchored retry.
                    _editorWorkspace.DetachWorkspaceSourceImage();
                }

                _editorWorkspace.DisposeWorkspace();
            }

            if (!_workspaceOwnsScreenshot && !_preserveRequestResourcesForRetry)
            {
                _request?.Screenshot?.Dispose();
            }

            DxgiAngleSurfaceSource.DisposePreviewResources(Interlocked.Exchange(ref _initialGpuReplacementResources, null));

            DxgiAngleSurfaceSource? gpuSource = Interlocked.Exchange(ref _gpuSurfaceSource, null);
            if (gpuSource != null)
            {
                gpuSource.Dispose();
                if (gpuSource.HasEverBoundPreviewTiles)
                {
                    _requiresReplacementGpuPreviewForRetry = true;
                }
            }
            if (!_preserveRequestResourcesForRetry)
            {
                Interlocked.Exchange(ref _gpuSnapshot, null)?.Dispose();
            }
            else
            {
                Interlocked.Exchange(ref _gpuSnapshot, null);
            }
            _viewModel?.Dispose();
            _viewModel = null;
        }
        catch (Exception ex)
        {
            closeException ??= ex;
        }
        finally
        {
            RegionCaptureIntegration.UnregisterWindow(this);
            if (!_preserveRequestResourcesForRetry)
            {
                _request?.Diagnostics?.PublishOnce();
            }

            AvaloniaRegionCaptureResult? result = _pendingResult;
            _pendingResult = null;

            if (closeException != null)
            {
                result?.Image.Dispose();
                _completionSource.TrySetException(closeException);
            }
            else if (!_completionSource.TrySetResult(result))
            {
                result?.Image.Dispose();
            }
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        try
        {
            CleanupOwnedResourcesOnClose();
        }
        finally
        {
            base.OnClosed(e);
        }
    }

    private void UpdateEscapeHookState()
    {
        IntPtr handle = TryGetPlatformHandle()?.Handle ?? _anchoredHandle;
        bool isArmed = !_closing && !_disposed && !_geometryRejected && _request != null &&
                       FocusManager?.GetFocusedElement() is not TextBox;
        RegionCaptureIntegration.UpdateWindowEscapeState(this, handle, isArmed);
    }

    private void OnCaptureHostFocusChanged(object? sender, FocusChangedEventArgs e)
    {
        UpdateEscapeHookState();
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        _windowDeactivated = false;
        ForgetReleasedHeldKeys();
        UpdateEscapeHookState();
        if (_clipCursorEnabled)
        {
            TryAcquireCursorClip();
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        _windowDeactivated = true;
        _suppressNextEscapeKeyUp = false;
        UpdateEscapeHookState();
        if (_clipCursorEnabled)
        {
            ReleaseCursorClip();
        }
    }

    private void EnsureWindowFocusedAndForeground(bool focusInputSurface)
    {
        if (_closing || _disposed)
        {
            return;
        }

        if (SimHarnessGuard.IsActive)
        {
            SimHarnessGuard.RecordFocusCallBlocked();
            UpdateEscapeHookState();
            return;
        }

        Activate();

        IntPtr handle = TryGetPlatformHandle()?.Handle ?? _anchoredHandle;
        if (OperatingSystem.IsWindows() && handle != IntPtr.Zero && NativeMethods.GetForegroundWindow() != handle)
        {
            NativeMethods.BringWindowToTop(handle);
            NativeMethods.SetForegroundWindow(handle);
        }

        if (focusInputSurface)
        {
            Focus();
            _regionInputSurface.Focus();
        }

        UpdateEscapeHookState();
    }

    private void TryAcquireCursorClip()
    {
        bool activeOrSim = IsActive || SimHarnessGuard.IsActive;
        if (!_clipCursorEnabled || _windowDeactivated || !activeOrSim || !IsGeometryInputAllowed || !OperatingSystem.IsWindows())
        {
            return;
        }

        IntPtr handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero) return;

        DrawingRectangle bounds = NativeMethods.GetWindowRect(handle);
        long generation = Volatile.Read(ref _sessionGeneration);
        if (bounds.Width > 0 && bounds.Height > 0 &&
            RegionCaptureCursorClip.TryAcquire(handle, generation, bounds))
        {
            _cursorClipHandle = handle;
            _cursorClipGeneration = generation;
        }
    }

    private void ReleaseCursorClip()
    {
        if (_cursorClipHandle != IntPtr.Zero)
        {
            RegionCaptureCursorClip.Release(_cursorClipHandle, _cursorClipGeneration);
            _cursorClipHandle = IntPtr.Zero;
            _cursorClipGeneration = 0;
        }
    }

    private static bool IsOsEscapeCombination(KeyModifiers modifiers)
    {
        return modifiers.HasFlag(KeyModifiers.Alt) ||
               modifiers.HasFlag(KeyModifiers.Meta) ||
               (modifiers.HasFlag(KeyModifiers.Control) && modifiers.HasFlag(KeyModifiers.Shift));
    }

    private bool TryHandleEscapeCancellation(object? source = null, KeyModifiers modifiers = KeyModifiers.None, bool deferCancelUntilKeyUp = false)
    {
        // A cloaked start-up rehearsal is not the user's capture: Escape must never end it (it ends itself).
        if (_closing || _disposed || _request == null || _geometryRejected || _cloakedForRehearsal)
        {
            return false;
        }

        if (IsOsEscapeCombination(modifiers))
        {
            return false;
        }

        if (deferCancelUntilKeyUp && _suppressNextEscapeKeyUp)
        {
            // Swallow auto-repeat KeyDown after a staged cancel until physical Escape is released.
            return true;
        }

        if (_editorWorkspace != null &&
            (_viewModel?.IsModalOpen == true || _viewModel?.IsEffectsPanelOpen == true) &&
            _editorWorkspace.CancelActiveInteractionOrSelection())
        {
            if (deferCancelUntilKeyUp)
            {
                _suppressNextEscapeKeyUp = true;
            }
            return true;
        }

        if (source is TextBox || FocusManager?.GetFocusedElement() is TextBox)
        {
            return false;
        }

        if (_editorWorkspace != null &&
            !_regionToolActive &&
            _editorWorkspace.CancelActiveInteractionOrSelection())
        {
            if (deferCancelUntilKeyUp)
            {
                _suppressNextEscapeKeyUp = true;
            }
            return true;
        }

        if (deferCancelUntilKeyUp)
        {
            if (!_pendingEscapeCancel)
            {
                _pendingEscapeCancel = true;
                long generation = Volatile.Read(ref _sessionGeneration);
                _ = CompletePendingEscapeCancelAfterDelayAsync(generation);
            }
            return true;
        }

        _pendingEscapeCancel = false;
        CancelCaptureFromEscape();
        return true;
    }

    private async Task CompletePendingEscapeCancelAfterDelayAsync(long generation)
    {
        await Task.Delay(150);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => FinishPendingEscapeCancel(generation));
    }

    private void FinishPendingEscapeCancel(long generation)
    {
        if (!_pendingEscapeCancel || _closing || _disposed || generation != Volatile.Read(ref _sessionGeneration))
        {
            return;
        }

        _pendingEscapeCancel = false;
        CancelCaptureFromEscape();
    }

    internal void HandleOsEscapeCancellation()
    {
        TryHandleEscapeCancellation(deferCancelUntilKeyUp: false);
    }

    // Keys whose held state is checked when the overlay opens: every key a hotkey or the overlay can use (letters,
    // digits, punctuation, numpad, function keys, modifiers and the rest). Avalonia's Key enum keeps A-Z, D0-D9, NumPad0-9
    // and F1-F24 in order. All ~140 checks take about 25 us.
    private static readonly (Key Key, int VirtualKey)[] KeysCheckedAtOpen = BuildKeysCheckedAtOpen();

    private static (Key Key, int VirtualKey)[] BuildKeysCheckedAtOpen()
    {
        List<(Key, int)> keys =
        [
            (Key.Tab, 0x09), (Key.Enter, 0x0D), (Key.Space, 0x20), (Key.PageUp, 0x21), (Key.PageDown, 0x22),
            (Key.End, 0x23), (Key.Home, 0x24), (Key.Left, 0x25), (Key.Up, 0x26), (Key.Right, 0x27), (Key.Down, 0x28),
            (Key.PrintScreen, 0x2C), (Key.Insert, 0x2D), (Key.Delete, 0x2E), (Key.Back, 0x08), (Key.OemTilde, 0xC0),
            (Key.LWin, 0x5B), (Key.RWin, 0x5C), (Key.LeftShift, 0xA0), (Key.RightShift, 0xA1),
            (Key.LeftCtrl, 0xA2), (Key.RightCtrl, 0xA3), (Key.LeftAlt, 0xA4), (Key.RightAlt, 0xA5),
            (Key.OemSemicolon, 0xBA), (Key.OemPlus, 0xBB), (Key.OemComma, 0xBC), (Key.OemMinus, 0xBD),
            (Key.OemPeriod, 0xBE), (Key.OemQuestion, 0xBF), (Key.OemOpenBrackets, 0xDB), (Key.OemPipe, 0xDC),
            (Key.OemCloseBrackets, 0xDD), (Key.OemQuotes, 0xDE), (Key.OemBackslash, 0xE2),
            (Key.Multiply, 0x6A), (Key.Add, 0x6B), (Key.Separator, 0x6C), (Key.Subtract, 0x6D), (Key.Decimal, 0x6E),
            (Key.Divide, 0x6F), (Key.Apps, 0x5D), (Key.Pause, 0x13), (Key.CapsLock, 0x14), (Key.NumLock, 0x90),
            (Key.Scroll, 0x91), (Key.Oem8, 0xDF), (Key.Clear, 0x0C),
            (Key.BrowserBack, 0xA6), (Key.BrowserForward, 0xA7), (Key.BrowserRefresh, 0xA8), (Key.BrowserStop, 0xA9),
            (Key.BrowserSearch, 0xAA), (Key.BrowserFavorites, 0xAB), (Key.BrowserHome, 0xAC), (Key.VolumeMute, 0xAD),
            (Key.VolumeDown, 0xAE), (Key.VolumeUp, 0xAF), (Key.MediaNextTrack, 0xB0), (Key.MediaPreviousTrack, 0xB1),
            (Key.MediaStop, 0xB2), (Key.MediaPlayPause, 0xB3), (Key.LaunchMail, 0xB4), (Key.SelectMedia, 0xB5),
            (Key.LaunchApplication1, 0xB6), (Key.LaunchApplication2, 0xB7)
        ];
        for (int i = 0; i < 26; i++) keys.Add((Key.A + i, 0x41 + i));
        for (int i = 0; i < 10; i++) keys.Add((Key.D0 + i, 0x30 + i));
        for (int i = 0; i < 10; i++) keys.Add((Key.NumPad0 + i, 0x60 + i));
        for (int i = 0; i < 24; i++) keys.Add((Key.F1 + i, 0x70 + i));
        return keys.ToArray();
    }

    private void RecordKeysHeldAtOpen()
    {
        _keysHeldAtOpen.Clear();
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        foreach ((Key key, int virtualKey) in KeysCheckedAtOpen)
        {
            if ((GetAsyncKeyState(virtualKey) & 0x8000) != 0)
            {
                _keysHeldAtOpen.Add(key);
            }
        }
    }

    // A held key's release can go to another window while the overlay is not active (activation refused, or taken away):
    // on activation, keys that are no longer down stop being ignored, so their next press is not lost.
    private void ForgetReleasedHeldKeys()
    {
        if (_keysHeldAtOpen.Count == 0 || !OperatingSystem.IsWindows())
        {
            return;
        }

        foreach ((Key key, int virtualKey) in KeysCheckedAtOpen)
        {
            if (_keysHeldAtOpen.Contains(key) && (GetAsyncKeyState(virtualKey) & 0x8000) == 0)
            {
                _keysHeldAtOpen.Remove(key);
            }
        }
    }

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int vKey);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !e.Handled && TryHandleEscapeCancellation(e.Source, e.KeyModifiers, deferCancelUntilKeyUp: true))
        {
            e.Handled = true;
            return;
        }

        if (!IsGeometryInputAllowed)
        {
            if (e.Key != Key.Escape)
            {
                e.Handled = true;
            }
            return;
        }

        if (_keysHeldAtOpen.Contains(e.Key))
        {
            // A key repeat of a key held since before the overlay opened (for example the hotkey's): not an action here.
            e.Handled = true;
            return;
        }

        // Focus navigation takes Tab before the editor's toolbar hotkeys see it, so a toolbar hotkey on Tab, such as
        // the rectangle region's default one, is used here. Not while a text box is typed in (a caption, a slider's
        // number): Tab there must not switch tools.
        if (_keyboardInputEnabled && !_closing && _request != null && e.Key == Key.Tab &&
            e.Source is not TextBox && FocusManager?.GetFocusedElement() is not TextBox &&
            _viewModel is { IsModalOpen: false } viewModel && viewModel.TrySelectToolForToolbarHotkey(e.Key, e.KeyModifiers))
        {
            e.Handled = true;
            return;
        }

        if (_keyboardInputEnabled && !_closing && e.Key == Key.H && e.KeyModifiers == KeyModifiers.Control)
        {
            _captureToolbar.Classes.Set("hidden", !_captureToolbar.Classes.Contains("hidden"));
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);

        if (!_keyboardInputEnabled || _closing || _request == null)
        {
            return;
        }

        if (_regionToolActive && _interaction == RegionInteraction.Creating &&
            (e.Key is Key.LeftShift or Key.RightShift))
        {
            UpdateSelectionDuringCreation(_lastCreationPoint, e.KeyModifiers | KeyModifiers.Shift);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter && !e.Handled &&
            _viewModel?.IsModalOpen != true && e.Source is not TextBox &&
            FocusManager?.GetFocusedElement() is not TextBox)
        {
            if (TryCompleteSelection("Enter pressed"))
            {
                e.Handled = true;
                return;
            }
        }

        if (_regionToolActive && e.Key == Key.Space)
        {
            e.Handled = true;
            Complete(new Rect(0, 0, _imageWidth, _imageHeight), "Space pressed (full screen)", includeWindowInfo: false);
            return;
        }

        if (_regionToolActive && e.Key == Key.OemTilde)
        {
            e.Handled = true;
            CompleteActiveMonitor("active monitor key pressed"); // OemTilde: the key left of 1 on US keyboards
            return;
        }

        if (_regionToolActive && e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
        {
            int distance = e.KeyModifiers.HasFlag(KeyModifiers.Shift)
                ? RegionCaptureOptions.MoveSpeedMaximum
                : RegionCaptureOptions.MoveSpeedMinimum;
            int dx = e.Key == Key.Left ? -distance : e.Key == Key.Right ? distance : 0;
            int dy = e.Key == Key.Up ? -distance : e.Key == Key.Down ? distance : 0;
            CaptureHelpers.SetCursorPosition(CaptureHelpers.GetCursorPosition().Add(dx, dy));
            e.Handled = true;
            return;
        }

        if (_regionToolActive && e.Key == Key.Delete && HasAnyRegion())
        {
            if (HasValidSelection())
            {
                ClearSelection();
            }
            else
            {
                RemoveRegion(_regions.Count - 1);
            }

            e.Handled = true;
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        // The release of a key held since before the overlay opened ends its exclusion. Modifier releases still update
        // the selection below; any other such release is not an action here.
        if (_keysHeldAtOpen.Remove(e.Key) &&
            e.Key is not (Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl))
        {
            e.Handled = true;
            return;
        }

        base.OnKeyUp(e);

        if ((_interaction is RegionInteraction.Creating or RegionInteraction.PendingHover) &&
            (e.Key is Key.LeftCtrl or Key.RightCtrl))
        {
            _isMovingSelectionDuringCreation = false;
            _wasControlHeldDuringCreation = false;
        }

        if (_keyboardInputEnabled && !_closing && _request != null && _regionToolActive &&
            _interaction == RegionInteraction.Creating && (e.Key is Key.LeftShift or Key.RightShift))
        {
            UpdateSelectionDuringCreation(_lastCreationPoint, e.KeyModifiers & ~KeyModifiers.Shift);
            e.Handled = true;
        }
    }

    private void ResolveControls()
    {
        _editorWorkspace = this.FindControl<EditorView>("EditorWorkspace")!;
        _regionInputSurface = this.FindControl<Grid>("RegionInputSurface")!;
        _capturedCursorImage = this.FindControl<Image>("CapturedCursorImage")!;
        _regionOverlay = this.FindControl<RegionSelectionOverlay>("RegionOverlay")!;
        _regionResizeNodeCanvas = this.FindControl<AvaloniaCanvas>("RegionResizeNodeCanvas")!;
        _regionTransform = this.FindControl<LayoutTransformControl>("RegionTransform")!;
        _captureToolbar = this.FindControl<Grid>("CaptureToolbar")!;
        _captureToolbar.LayoutUpdated += OnCaptureToolbarLayoutUpdated;
        _captureToolbarScale = this.FindControl<LayoutTransformControl>("CaptureToolbarScale")!;
        _annotationToolbar = this.FindControl<AnnotationToolbar>("CaptureAnnotationToolbar")!;
        _magnifierPanel = this.FindControl<StackPanel>("MagnifierPanel")!;
        _magnifierPanel.RenderTransformOrigin = RelativePoint.TopLeft;
        _magnifierPanel.RenderTransform = new TransformGroup { Children = { _magnifierScale, _magnifierTransform } };
        _magnifierView = this.FindControl<Grid>("MagnifierView")!;
        _magnifierImage = this.FindControl<Image>("MagnifierImage")!;
        _magnifierPixelGrid = this.FindControl<MagnifierPixelGrid>("MagnifierPixelGrid")!;
        _magCircleOuter = this.FindControl<Control>("MagnifierCircleOuter")!;
        _magCircleInner = this.FindControl<Control>("MagnifierCircleInner")!;
        _magSquareOuter = this.FindControl<Control>("MagnifierSquareOuter")!;
        _magSquareInner = this.FindControl<Control>("MagnifierSquareInner")!;
        _magContentGrid = this.FindControl<Grid>("MagnifierContent")!;
        _pointerInfoPanel = this.FindControl<Border>("PointerInfoPanel")!;
        _pointerInfoText = this.FindControl<TextBlock>("PointerInfoText")!;
        _selectionInfoPanel = this.FindControl<Border>("SelectionInfoPanel")!;
        _selectionInfoPanel.RenderTransformOrigin = RelativePoint.TopLeft;
        _selectionInfoPanel.RenderTransform = _selectionInfoScale;
        _selectionInfoText = this.FindControl<TextBlock>("SelectionInfoText")!;
    }

    private async Task<bool> CopyWorkspaceImageAsync()
    {
        if (!IsGeometryInputAllowed) return false;

        // Fast non-blocking Ctrl+C when no annotations exist: keep full readback, cursor composite, PNG, and DIB
        // completely off the UI thread so overlay Ctrl+C yields UI control in < 1 ms while writing OS-owned HGLOBALs.
        if (!_editorWorkspace.HasWorkspaceAnnotations)
        {
            if (_gpuSnapshot != null && !_editorWorkspace.HasCpuWorkspaceImage)
            {
                DxgiGpuDesktopSnapshot snap = _gpuSnapshot;
                if (!snap.TryRetainLease()) return false;

                SKBitmap? cursorClone = null;
                int ownershipClaimedByFactory = 0;
                try
                {
                    cursorClone = (!_cursorPromotedToAnnotation && _pendingCursorBitmap != null)
                        ? _pendingCursorBitmap.Copy()
                        : null;
                    DrawingPoint cursorPos = _pendingCursorPosition;

                    return await ClipboardHelpers.CopyDeferredImageAsync(() =>
                    {
                        Interlocked.Exchange(ref ownershipClaimedByFactory, 1);
                        SKBitmap? full = null;
                        try
                        {
                            full = snap.ReadbackFullBitmap();
                            if (cursorClone != null)
                            {
                                using SKCanvas canvas = new(full);
                                canvas.DrawBitmap(cursorClone, cursorPos.X, cursorPos.Y);
                            }
                            SKBitmap owned = full;
                            full = null;
                            return owned;
                        }
                        finally
                        {
                            full?.Dispose();
                            cursorClone?.Dispose();
                            snap.ReleaseLease();
                        }
                    }, knownOpaque: _request?.ScreenshotIsOpaque == true);
                }
                finally
                {
                    if (Interlocked.Exchange(ref ownershipClaimedByFactory, 1) == 0)
                    {
                        cursorClone?.Dispose();
                        snap.ReleaseLease();
                    }
                }
            }

            if (_request?.Screenshot != null && !_editorWorkspace.HasWorkspaceAnnotations)
            {
                SKBitmap? sourceCopy = _editorWorkspace.GetSource();
                if (sourceCopy == null) return false;

                SKBitmap? cursorClone = null;
                int ownershipClaimedByFactory = 0;
                try
                {
                    cursorClone = (!_cursorPromotedToAnnotation && _pendingCursorBitmap != null)
                        ? _pendingCursorBitmap.Copy()
                        : null;
                    DrawingPoint cursorPos = _pendingCursorPosition;

                    return await ClipboardHelpers.CopyDeferredImageAsync(() =>
                    {
                        Interlocked.Exchange(ref ownershipClaimedByFactory, 1);
                        try
                        {
                            if (cursorClone != null)
                            {
                                using SKCanvas canvas = new(sourceCopy);
                                canvas.DrawBitmap(cursorClone, cursorPos.X, cursorPos.Y);
                            }
                            return sourceCopy;
                        }
                        catch
                        {
                            sourceCopy.Dispose();
                            throw;
                        }
                        finally
                        {
                            cursorClone?.Dispose();
                        }
                    }, knownOpaque: _request?.ScreenshotIsOpaque == true);
                }
                finally
                {
                    if (Interlocked.Exchange(ref ownershipClaimedByFactory, 1) == 0)
                    {
                        cursorClone?.Dispose();
                        sourceCopy.Dispose();
                    }
                }
            }
        }

        if (_gpuSnapshot != null && !_editorWorkspace.HasCpuWorkspaceImage && !_editorWorkspace.EnsureCpuWorkspaceImage())
        {
            return false;
        }

        if (!_cursorPromotedToAnnotation && _pendingCursorBitmap != null)
        {
            PromotePendingCursorToAnnotation();
        }

        using SKBitmap? snapshot = _editorWorkspace.GetSnapshot();
        return snapshot != null && (await ClipboardHelpers.CopyImageAsync(snapshot)).Count > 0;
    }

    private void InitializeCaptureWorkspace()
    {
        if (_request == null)
        {
            return;
        }

        _boundEditorOptions = _request.ImageEditorOptions;
        _viewModel = new MainViewModel(_request.ImageEditorOptions)
        {
            WorkspaceCopyImageAsync = CopyWorkspaceImageAsync,
            ShowFileMenu = false,
            ShowTaskButtons = false,
            ShowBottomToolbar = false,
            ShowToolbars = false,
            ShowStartScreen = false,
            UseContinueWorkflow = false,
            AllowAutoExpandCanvas = false
        };
        _boundEnableAnnotations = _request.EnableAnnotations;
        _boundToolbarSignature = BuildToolbarSignature(_request.EnableAnnotations, _request.RegionCaptureOptions.ToolbarItems);
        _viewModel.SetHostToolbarItems(_request.EnableAnnotations
            ? RegionCaptureToolbar.CreateItems(_request.RegionCaptureOptions.ToolbarItems)
            : []);
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.ToolSelectionRequested += OnAnnotationToolSelected;
        _viewModel.HostToolbarItemRequested += OnHostToolbarItemRequested;

        _editorWorkspace.DataContext = _viewModel;
        _annotationToolbar.ShowToolOptions = false;
        _annotationToolbar.IsVisible = _request.EnableAnnotations;
        _annotationToolbar.DataContext = _viewModel.ToolbarAdapter;
        _editorWorkspace.AttachHostAnnotationToolbar(_annotationToolbar);

        if (_request.RegionCaptureOptions.CompactToolbar)
        {
            _annotationToolbar.IsCompact = true;
            _annotationToolbar.MainToolbarCornerRadius = new CornerRadius(3);
        }

        _regionInputSurface.Width = _imageWidth;
        _regionInputSurface.Height = _imageHeight;
        _regionOverlay.DimAlpha = GetDimAlpha(_request.RegionCaptureOptions);
        _regionOverlay.DimAllExceptSelection = _request.RegionCaptureOptions.DimAllExceptSelection;
        _regionOverlay.ShowCenterCrosshair = _request.RegionCaptureOptions.ShowCenterCrosshair;
        _regionOverlay.ShowCursorCrosshair = _request.RegionCaptureOptions.ShowScreenCrosshair;
        _cursorScaling = GetInitialScaling();
        _regionInputSurface.Cursor = CursorAssetLoader.GetCrosshairCursor(_cursorScaling);
        InitializeRegionResizeNodes();

        _magnifierView.IsVisible = IsMagnifierShown;
        ApplyMagnifierShape();
        _pointerInfoPanel.IsVisible = _request.RegionCaptureOptions.ShowInfo;
        _magnifierPanel.IsVisible = _magnifierView.IsVisible || _pointerInfoPanel.IsVisible;
        _viewModel.SetActiveHostToolbarItem(RegionCaptureToolbar.GetItemId(_regionShape));
        _viewModel.SetHostToolbarToolsActive(false);
        _hostToolbarInDefaultRectangleState = _regionShape == RegionShape.Rectangle;
        Title = Localization.Strings.BaseRegionForm_InitializeComponent_Region_capture;
    }

    private static string BuildToolbarSignature(bool enableAnnotations, IReadOnlyList<ImageEditorToolbarItemOptions>? items)
    {
        if (!enableAnnotations)
        {
            return "off";
        }

        if (items == null || items.Count == 0)
        {
            return "default";
        }

        System.Text.StringBuilder sb = new(items.Count * 24);
        for (int i = 0; i < items.Count; i++)
        {
            ImageEditorToolbarItemOptions item = items[i];
            sb.Append(item.Id).Append('|')
                .Append(item.BeginGroup.HasValue ? (item.BeginGroup.Value ? '1' : '0') : 'n').Append('|')
                .Append(item.SpacerWidth).Append('|')
                .Append(item.HideSpacerLine ? '1' : '0').Append('|')
                .Append(item.IsVisible ? '1' : '0').Append('|')
                .Append(item.Hotkey).Append('|')
                .Append(item.SecondaryHotkey ?? "\0").Append(';');
        }
        return sb.ToString();
    }

    private void ApplyMagnifierShape()
    {
        if (_request == null)
        {
            return;
        }

        RegionCaptureOptions options = _request.RegionCaptureOptions;
        int magnifierSize = Math.Clamp(options.MagnifierSize,
            RegionCaptureOptions.MagnifierSizeMinimum,
            RegionCaptureOptions.MagnifierSizeMaximum);
        options.MagnifierSize = magnifierSize;
        bool useSquare = options.UseSquareMagnifier;
        if (_appliedMagnifierSize == magnifierSize && _appliedMagnifierSquare == useSquare)
        {
            return;
        }

        _appliedMagnifierSize = magnifierSize;
        _appliedMagnifierSquare = useSquare;
        double outerSize = magnifierSize + 2;

        _magCircleOuter.IsVisible = !useSquare;
        _magCircleInner.IsVisible = !useSquare;
        _magSquareOuter.IsVisible = useSquare;
        _magSquareInner.IsVisible = useSquare;

        _magnifierView.Width = outerSize;
        _magnifierView.Height = outerSize;
        _magCircleOuter.Width = outerSize;
        _magCircleOuter.Height = outerSize;
        _magSquareOuter.Width = outerSize;
        _magSquareOuter.Height = outerSize;
        _magCircleInner.Width = magnifierSize;
        _magCircleInner.Height = magnifierSize;
        _magSquareInner.Width = magnifierSize;
        _magSquareInner.Height = magnifierSize;

        _magContentGrid.Width = magnifierSize;
        _magContentGrid.Height = magnifierSize;
        _magnifierImage.Width = magnifierSize;
        _magnifierImage.Height = magnifierSize;
        _magContentGrid.Clip = useSquare
            ? null
            : new EllipseGeometry(new Rect(0, 0, magnifierSize, magnifierSize));
    }

    private void InitializeRegionResizeNodes()
    {
        double scaling = GetInitialScaling();
        foreach (SelectionResizeNodeKind node in SelectionResizeNode.RectangleNodes)
        {
            Border control = SelectionResizeNode.Create(
                0,
                0,
                node,
                CursorAssetLoader.GetOpenHandCursor(scaling));
            _regionResizeNodeCanvas.Children.Add(control);
            _regionResizeNodes.Add(node, control);
        }
    }

    private void SetRegionResizeNodesVisible(bool visible)
    {
        _regionResizeNodeCanvas.IsVisible = visible;
        if (visible)
        {
            UpdateRegionResizeNodePositions();
        }
    }

    private void UpdateRegionResizeNodePositions()
    {
        Rect selection = _regionOverlay.SelectionRectangle;
        if (!RegionSelectionOverlay.IsValid(selection))
        {
            return;
        }

        foreach ((SelectionResizeNodeKind node, Border control) in _regionResizeNodes)
        {
            SelectionResizeNode.SetPosition(control, SelectionResizeNode.GetPosition(selection, node));
        }
    }

    /// <summary>
    /// Runs the open path on a tiny workspace without showing the window: XAML, styles, templates, view model,
    /// toolbar, icons and one layout pass. Used once at idle time so the first real capture opens as fast as later ones.
    /// </summary>
    internal void WarmUpHidden()
    {
        PrepareWorkspace();
        ApplyPixelSize();

        // A window that was never shown is invisible, so layout skips it. Measure and render its content directly.
        if (Content is Control content)
        {
            Size size = new Size(Width, Height);
            content.Measure(size);
            content.Arrange(new Rect(size));
            using RenderTargetBitmap target = new RenderTargetBitmap(
                new PixelSize(Math.Max(1, (int)Math.Ceiling(size.Width)), Math.Max(1, (int)Math.Ceiling(size.Height))));
            target.Render(content);
        }
    }

    /// <summary>
    /// Loads the screenshot (or zero-copy GPU surface) before the window is shown, so the first layout pass and the first
    /// rendered frame already contain it. OnOpened only corrects the scale if the monitor DPI differs.
    /// </summary>
    private void PrepareWorkspace()
    {
        if (_request == null || _viewModel == null)
        {
            return;
        }

        _request.Diagnostics?.RecordPrepareWorkspaceStart();
        if (!HasOpenedOnce || GetRenderScaling() != _appliedPixelScaling)
        {
            UpdatePixelTransforms();
        }
        if (!HasOpenedOnce)
        {
            _editorWorkspace.ConfigureForFullscreenWorkspace();
        }

        if (_gpuSnapshot != null)
        {
            List<DxgiPreviewResource>? initialReplacements = Interlocked.Exchange(ref _initialGpuReplacementResources, null);
            _gpuSurfaceSource = new DxgiAngleSurfaceSource(
                _gpuSnapshot,
                _request.Diagnostics,
                () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (!_disposed && !_closing)
                    {
                        _editorWorkspace.InvalidateCanvas();
                    }
                }, Avalonia.Threading.DispatcherPriority.Render),
                initialReplacements);
            _editorWorkspace.LoadWorkspaceDirectSurface(
                _gpuSurfaceSource,
                MaterializeCpuImageFromGpuSnapshot,
                PromotePendingCursorToAnnotation);
            _workspacePrepared = true;
        }
        else if (_request.Screenshot != null)
        {
            _editorWorkspace.LoadWorkspaceImage(_request.Screenshot, _request.ScreenshotIsOpaque);
            _workspaceOwnsScreenshot = true;
            _workspacePrepared = true;
            if (_pendingCursorBitmap != null)
            {
                _editorWorkspace.SetBeforeFirstUserEditCallback(PromotePendingCursorToAnnotation);
            }
        }
        else
        {
            throw new InvalidOperationException("Capture request has neither a CPU screenshot nor a GPU snapshot.");
        }

        if (_pendingCursorBitmap != null)
        {
            ShowDeferredCursorVisual(_pendingCursorBitmap, _pendingCursorPosition);
        }

        _request.Diagnostics?.RecordPrepareWorkspaceEnd();
    }

    private SKBitmap? MaterializeCpuImageFromGpuSnapshot()
    {
        if (_gpuSnapshot == null || _disposed) return null;
        return _gpuSnapshot.ReadbackFullBitmap();
    }

    private unsafe void ShowDeferredCursorVisual(SKBitmap cursor, DrawingPoint position)
    {
        int width = cursor.Width;
        int height = cursor.Height;
        if (width <= 0 || height <= 0)
        {
            ClearDeferredCursorVisual(disposeBitmap: false);
            return;
        }

        WriteableBitmap? wb = _cursorOverlayBitmap;
        bool createdNew = false;
        if (wb == null || wb.PixelSize.Width != width || wb.PixelSize.Height != height)
        {
            ClearDeferredCursorVisual(disposeBitmap: true);
            wb = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            createdNew = true;
        }

        try
        {
            using ILockedFramebuffer fb = wb.Lock();
            IntPtr srcPixels = cursor.GetPixels();
            if (cursor.ColorType == SKColorType.Bgra8888 && cursor.AlphaType == SKAlphaType.Premul && srcPixels != IntPtr.Zero)
            {
                int srcStride = cursor.RowBytes;
                int dstStride = fb.RowBytes;
                int copyBytes = width * 4;
                byte* sBase = (byte*)srcPixels;
                byte* dBase = (byte*)fb.Address;
                for (int y = 0; y < height; y++)
                {
                    Buffer.MemoryCopy(sBase + (long)y * srcStride, dBase + (long)y * dstStride, dstStride, copyBytes);
                }
                GC.KeepAlive(cursor);
            }
            else
            {
                SKImageInfo info = new(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
                using SKSurface surface = SKSurface.Create(info, fb.Address, fb.RowBytes);
                if (surface != null)
                {
                    surface.Canvas.Clear(SKColors.Transparent);
                    surface.Canvas.DrawBitmap(cursor, 0, 0);
                }
            }
        }
        catch
        {
            if (createdNew) wb.Dispose();
            throw;
        }

        _cursorOverlayBitmap = wb;
        if (!ReferenceEquals(_capturedCursorImage.Source, wb))
        {
            _capturedCursorImage.Source = wb;
        }
        else
        {
            _capturedCursorImage.InvalidateVisual();
        }
        AvaloniaCanvas.SetLeft(_capturedCursorImage, position.X);
        AvaloniaCanvas.SetTop(_capturedCursorImage, position.Y);
        if (!_capturedCursorImage.IsVisible)
        {
            _capturedCursorImage.IsVisible = true;
        }
    }

    private void ClearDeferredCursorVisual(bool disposeBitmap = false)
    {
        if (_capturedCursorImage != null)
        {
            if (_capturedCursorImage.IsVisible)
            {
                _capturedCursorImage.IsVisible = false;
            }
            if (_capturedCursorImage.Source != null)
            {
                _capturedCursorImage.Source = null;
            }
        }

        if (disposeBitmap)
        {
            _cursorOverlayBitmap?.Dispose();
            _cursorOverlayBitmap = null;
        }
    }

    private void PromotePendingCursorToAnnotation()
    {
        if (_cursorPromotedToAnnotation || _pendingCursorBitmap == null || _disposed)
        {
            return;
        }

        _cursorPromotedToAnnotation = true;
        SKBitmap cursor = _pendingCursorBitmap;
        _pendingCursorBitmap = null;
        ClearDeferredCursorVisual();
        _editorWorkspace.InsertWorkspaceImageAnnotation(cursor, new Point(_pendingCursorPosition.X, _pendingCursorPosition.Y), insertAtBottom: true);
    }

    private bool IsActiveSession(MainViewModel? expectedViewModel) =>
        !_closing && !_disposed && expectedViewModel != null && ReferenceEquals(_viewModel, expectedViewModel);

    private void OnOpened(object? sender, EventArgs e)
    {
        if (HasOpenedOnce)
        {
            return;
        }

        HasOpenedOnce = true;
        _ = OnSessionShownAsync(isWarmReuse: false);
    }

    private async Task OnSessionShownAsync(bool isWarmReuse)
    {
        MainViewModel? vm = _viewModel;
        AvaloniaRegionCaptureRequest? req = _request;
        long generation = Volatile.Read(ref _sessionGeneration);

        try
        {
            if (req == null || !ReferenceEquals(_request, req) || !IsActiveSession(vm) || _geometryRejected)
            {
                CancelCapture("the window opened without a capture");
                return;
            }

            if (req.Prewarm && _cloakedForRehearsal)
            {
                await RunCloakedRehearsalAsync(req, vm, generation);
                return;
            }

            if (req.Prewarm)
            {
                try
                {
                    await WaitForRenderedFrameAsync(500);
                }
                catch
                {
                }

                if (ReferenceEquals(_request, req) && generation == Volatile.Read(ref _sessionGeneration) && !_disposed)
                {
                    EndReason = "prewarm";
                    _closing = true;
                    _pendingResult = null;
                    WasTrimmedForIdle = true;
                    if (AllowReuse)
                    {
                        ParkWindowForReuse();
                    }
                    else
                    {
                        _allowNativeClose = true;
                        Close();
                    }
                }
                return;
            }

            req.Diagnostics?.RecordOpenedEvent();

            if (SimHarnessGuard.IsActive && !SimHarnessGuard.EnsureWindowCloakedAndVerified(this))
            {
                AllowReuse = false;
                CancelCapture("sim harness fail-closed: cloak verification failed");
                return;
            }

            bool needsFullDesktopPlacementAndLog = !isWarmReuse || !HasVerifiedFullDesktopSession;
            if (needsFullDesktopPlacementAndLog)
            {
                ApplyPixelSize();
                Helpers.EnsureWindowPosition(this, req.ScreenBounds.X, req.ScreenBounds.Y);
                _appliedScreenBounds = req.ScreenBounds;
            }
            if (GetRenderScaling() != _appliedPixelScaling)
            {
                UpdatePixelTransforms();
            }

            // Geometry gate #1 (post-placement): verify HWND DPI, RenderScaling*96, and physical client rect.
            if (!VerifyWindowGeometry(out string? placementMismatch))
            {
                RejectGeometryForRetry(placementMismatch);
                return;
            }

            IntPtr trackedHandle = TryGetPlatformHandle()?.Handle ?? _anchoredHandle;
            if (_anchoredHandle == IntPtr.Zero && trackedHandle != IntPtr.Zero)
            {
                _anchoredHandle = trackedHandle;
            }

            if (needsFullDesktopPlacementAndLog)
            {
                WindowGeometryLog.Record(this, "Region capture", req.ScreenBounds,
                    new System.Drawing.Size(_imageWidth, _imageHeight), GetGeometryChecks, trackDpiChanges: true,
                    isStillValid: h => h != IntPtr.Zero &&
                                       (trackedHandle == IntPtr.Zero || h == trackedHandle) &&
                                       ReferenceEquals(_request, req) &&
                                       generation == Volatile.Read(ref _sessionGeneration) &&
                                       IsActiveSession(vm) &&
                                       !_geometryRejected);
            }

            EnsureWindowFocusedAndForeground(focusInputSurface: true);

            DrawingPoint cursorPosition = CaptureHelpers.GetCursorPosition();
            _lastPointerPoint = ClampPoint(new Point(
                cursorPosition.X - req.ScreenBounds.X,
                cursorPosition.Y - req.ScreenBounds.Y));
            UpdateToolbarPosition(new PixelPoint(cursorPosition.X, cursorPosition.Y));

            if (needsFullDesktopPlacementAndLog)
            {
                // First full-desktop open: wait for settled layout pass, then re-verify geometry before enabling input, clipping, or completion.
                TaskCompletionSource<bool> settledTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Avalonia.Threading.Dispatcher.UIThread.Post(
                    () => settledTcs.TrySetResult(true),
                    Avalonia.Threading.DispatcherPriority.Loaded);
                await settledTcs.Task;

                if (!ReferenceEquals(_request, req) || generation != Volatile.Read(ref _sessionGeneration) || !IsActiveSession(vm) || _geometryRejected)
                {
                    return;
                }

                if (!VerifyWindowGeometry(out string? settledMismatch))
                {
                    RejectGeometryForRetry(settledMismatch);
                    return;
                }
            }

            _geometryVerified = true;
            HasVerifiedFullDesktopSession = true;
            if (_compositorRenderedTimestamp != 0)
            {
                req.Diagnostics?.RecordCompositorRendered(_compositorRenderedTimestamp);
            }
            TryAcquireCursorClip();
            _ = LoadWindowRegionsAsync(vm, generation);

            // Defer GPU staging Map for magnifier/HUD until after Frame 1 paints so opening pixels never stall on GPU readback.
            if (_gpuSnapshot != null)
            {
                Point initialPoint = _lastPointerPoint;
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_request, req) && generation == Volatile.Read(ref _sessionGeneration) &&
                        IsActiveSession(vm) && _geometryVerified && !_geometryRejected)
                    {
                        UpdateHud(initialPoint);
                    }
                }, Avalonia.Threading.DispatcherPriority.Background);
            }
            else
            {
                UpdateHud(_lastPointerPoint);
            }

            if (ReferenceEquals(_request, req) && generation == Volatile.Read(ref _sessionGeneration) &&
                IsActiveSession(vm) && _geometryVerified && !_geometryRejected)
            {
                RecordKeysHeldAtOpen();
                _keyboardInputEnabled = true;
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_request, req) && generation == Volatile.Read(ref _sessionGeneration) &&
                IsActiveSession(vm) && !_geometryRejected)
            {
                _startupException = ex;
                CancelCapture("the window failed to open");
            }
        }
    }

    /// <summary>
    /// Start-up rehearsal of a whole capture while the window is cloaked: the same placement, geometry check, layout,
    /// toolbar position, HUD, magnifier and window detection as a first real open, rendered at full size, then parked
    /// shrunk to 1x1. The first real capture then reuses a window whose XAML, layout, shaders, CPU glyph cache and code
    /// paths are warm; it regrows its swapchain (as after any idle release, overlapped with the desktop acquisition) and
    /// re-uploads the glyphs it draws (the start-up release freed the text atlases).
    /// Input, focus, the Escape hook and the cursor clip stay off: the window is never registered as an active capture,
    /// is not topmost, cannot be activated or hit while cloaked, and its input handlers are closed.
    /// </summary>
    private async Task RunCloakedRehearsalAsync(AvaloniaRegionCaptureRequest req, MainViewModel? vm, long generation)
    {
        // A user capture that starts meanwhile gets its own window; stop rehearsing as soon as one is under way (acquiring,
        // open, or started since), so it never waits behind this one. Being activated anyway also ends it.
        int userCapturesAtStart = RegionCaptureIntegration.UserCaptureActivityCount;
        bool StillCurrent() => ReferenceEquals(_request, req) && generation == Volatile.Read(ref _sessionGeneration) &&
            IsActiveSession(vm) && !_geometryRejected && !IsActive &&
            RegionCaptureIntegration.ActiveWindowCount == 0 && !RegionCaptureIntegration.IsCaptureInFlight &&
            RegionCaptureIntegration.UserCaptureActivityCount == userCapturesAtStart;

        bool verified = false;
        bool shrunk = false;
        string? mismatch = null;
        try
        {
            // Show() just reapplied Avalonia's window styles: confirm WS_EX_NOACTIVATE is still set before going on.
            if (!AddRehearsalInputGuards(TryGetPlatformHandle()?.Handle ?? IntPtr.Zero))
            {
                DebugHelper.WriteLine("Region capture rehearsal skipped: the cloaked window could not be kept from activation.");
                return;
            }

            ApplyPixelSize();
            Helpers.EnsureWindowPosition(this, req.ScreenBounds.X, req.ScreenBounds.Y);
            _appliedScreenBounds = req.ScreenBounds;
            if (GetRenderScaling() != _appliedPixelScaling)
            {
                UpdatePixelTransforms();
            }

            if (VerifyWindowGeometry(out mismatch))
            {
                // Display diagnostics keep the first full-desktop open of each overlay window; for a rehearsed window
                // that is this one, since the captures after it reuse the verified window and record nothing.
                IntPtr trackedHandle = TryGetPlatformHandle()?.Handle ?? _anchoredHandle;
                WindowGeometryLog.Record(this, "Region capture (start-up rehearsal)", req.ScreenBounds,
                    new System.Drawing.Size(_imageWidth, _imageHeight), GetGeometryChecks, trackDpiChanges: true,
                    isStillValid: h => h != IntPtr.Zero && h == trackedHandle && ReferenceEquals(_request, req) &&
                                       generation == Volatile.Read(ref _sessionGeneration) && !WasTrimmedForIdle &&
                                       IsActiveSession(vm) && !_geometryRejected);

                DrawingPoint cursorPosition = CaptureHelpers.GetCursorPosition();
                _lastPointerPoint = ClampPoint(new Point(
                    cursorPosition.X - req.ScreenBounds.X,
                    cursorPosition.Y - req.ScreenBounds.Y));
                UpdateToolbarPosition(new PixelPoint(cursorPosition.X, cursorPosition.Y));

                TaskCompletionSource<bool> settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Avalonia.Threading.Dispatcher.UIThread.Post(() => settled.TrySetResult(true), Avalonia.Threading.DispatcherPriority.Loaded);
                await settled.Task;

                if (StillCurrent() && VerifyWindowGeometry(out mismatch))
                {
                    verified = true;
                    _geometryVerified = true;
                    HasVerifiedFullDesktopSession = true;

                    // Frame 1 at full size: overlay, toolbar and text shaders, layout at the real size.
                    await WaitForRenderedFrameAsync(1000);

                    if (StillCurrent())
                    {
                        // What a real capture draws right after frame 1: magnifier readback, pointer info text and,
                        // once the window list arrives, the hovered window highlight.
                        UpdateHud(_lastPointerPoint);
                        await LoadWindowRegionsAsync(vm, generation);
                        if (StillCurrent())
                        {
                            await WaitForRenderedFrameAsync(1000);
                        }
                    }

                    if (StillCurrent())
                    {
                        // Park shrunk, as the idle release would: the full-size buffers are only needed while drawing,
                        // so they are given back now instead of after the first quiet period. The first capture then
                        // grows the window back, overlapped with its desktop acquisition, like any capture after idle.
                        Width = 1;
                        Height = 1;
                        Helpers.EnsureWindowPosition(this, -32000, -32000);
                        await WaitForRenderedFrameAsync(500);
                        await WaitForRenderedFrameAsync(500);
                        WasTrimmedForIdle = true;
                        shrunk = true;
                    }
                }
            }

            if (!verified && mismatch != null)
            {
                DebugHelper.WriteLine($"Region capture rehearsal skipped: {mismatch}");
            }
        }
        catch (Exception ex)
        {
            verified = false;
            DebugHelper.WriteException(ex, "Region capture rehearsal failed.");
        }
        finally
        {
            if (ReferenceEquals(_request, req) && generation == Volatile.Read(ref _sessionGeneration) && !_disposed)
            {
                EndReason = "prewarm";
                _closing = true;
                _pendingResult = null;
                _geometryVerified = false;
                // Only a finished rehearsal is parked. One cut short (a user capture started) still holds full-size
                // buffers, so it is closed and the user's own window becomes the parked one.
                if (AllowReuse && verified && shrunk)
                {
                    ParkWindowForReuse();
                }
                else
                {
                    HasVerifiedFullDesktopSession = false;
                    AllowReuse = false;
                    BeginRetireAndClose();
                }
            }
        }
    }

    private async Task WaitForRenderedFrameAsync(int timeoutMs)
    {
        Compositor? compositor = ElementComposition.GetElementVisual(this)?.Compositor;
        if (compositor != null)
        {
            InvalidateVisual();
            await Task.WhenAny(compositor.RequestCompositionBatchCommitAsync().Rendered, Task.Delay(timeoutMs));
        }
    }

    /// <summary>
    /// Sets DWMWA_CLOAK and reads DWMWA_CLOAKED back, so a silent no-op is reported as a failure. A cloaked window is still
    /// composed by DWM and renders normally, but it is never drawn on screen and WindowFromPoint skips it.
    /// </summary>
    private static bool TrySetCloaked(IntPtr handle, bool cloaked, out bool attributeSet)
    {
        attributeSet = false;
        if (!OperatingSystem.IsWindows() || handle == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            int value = cloaked ? 1 : 0;
            if (NativeMethods.DwmSetWindowAttribute(handle, (int)DWMWINDOWATTRIBUTE.DWMWA_CLOAK, ref value, sizeof(int)) != 0)
            {
                return false;
            }

            attributeSet = true;
            return NativeMethods.DwmGetWindowAttribute(handle, (int)DWMWINDOWATTRIBUTE.DWMWA_CLOAKED, out int state, sizeof(int)) == 0 &&
                (state != 0) == cloaked;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// While the rehearsal runs cloaked, Windows could still pick the window, for example to activate the next window
    /// when the user closes the one in front. Keep it out of the way: WS_EX_NOACTIVATE (kept through Avalonia's own style
    /// updates by the styles callback), no activation by a click and no hit. Its input handlers are closed as well
    /// (<see cref="IsGeometryInputAllowed"/>). Removed again when the window is parked.
    /// </summary>
    private bool AddRehearsalInputGuards(IntPtr handle)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        if (!_rehearsalGuardsAdded)
        {
            Win32Properties.AddWindowStylesCallback(this, OnRehearsalWindowStyles);
            Win32Properties.AddWndProcHookCallback(this, OnRehearsalWndProc);
            _rehearsalGuardsAdded = true;
        }

        return SetNoActivateStyle(handle, true);
    }

    private bool RemoveRehearsalInputGuards(IntPtr handle)
    {
        if (!OperatingSystem.IsWindows() || !_rehearsalGuardsAdded)
        {
            return true;
        }

        Win32Properties.RemoveWindowStylesCallback(this, OnRehearsalWindowStyles);
        Win32Properties.RemoveWndProcHookCallback(this, OnRehearsalWndProc);
        _rehearsalGuardsAdded = false;
        return SetNoActivateStyle(handle, false);
    }

    private (uint style, uint exStyle) OnRehearsalWindowStyles(uint style, uint exStyle) =>
        _cloakedForRehearsal ? (style, exStyle | WsExNoActivate) : (style, exStyle);

    private IntPtr OnRehearsalWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_cloakedForRehearsal)
        {
            if (msg == WmNcHitTest)
            {
                handled = true;
                return HitTestTransparent;
            }

            if (msg == WmMouseActivate)
            {
                handled = true;
                return new IntPtr(MouseActivateNoActivate);
            }
        }

        return IntPtr.Zero;
    }

    /// <summary>Sets or clears WS_EX_NOACTIVATE and reads it back; false when the style did not end up as asked.</summary>
    private static bool SetNoActivateStyle(IntPtr handle, bool on)
    {
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        long exStyle = (long)NativeMethods.GetWindowLong(handle, NativeConstants.GWL_EXSTYLE);
        long wanted = on ? exStyle | WsExNoActivate : exStyle & ~(long)WsExNoActivate;
        if (wanted != exStyle)
        {
            NativeMethods.SetWindowLong(handle, NativeConstants.GWL_EXSTYLE, (IntPtr)wanted);
        }

        bool hasStyle = ((long)NativeMethods.GetWindowLong(handle, NativeConstants.GWL_EXSTYLE) & WsExNoActivate) != 0;
        return hasStyle == on;
    }

    private bool VerifyWindowGeometry(out string? mismatchReason)
    {
        mismatchReason = null;
        if (_request == null)
        {
            mismatchReason = "Missing capture request.";
            return false;
        }

        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        IntPtr handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
        {
            mismatchReason = "Overlay HWND is unavailable.";
            return false;
        }

        if (_anchoredHandle != IntPtr.Zero && handle != _anchoredHandle)
        {
            mismatchReason = "Overlay HWND changed after anchoring.";
            return false;
        }

        if (!RegionCaptureFixedScale.TryGetNativeWindowGeometry(handle, out uint windowDpi,
            out DrawingPoint clientOrigin, out System.Drawing.Size clientSize))
        {
            mismatchReason = "Unable to query native window geometry.";
            return false;
        }

        double renderDpi = GetRenderScaling() * 96.0;
        if (!_hasExpectedAnchorDpi || _expectedAnchorDpi == 0)
        {
            mismatchReason = "Unable to independently resolve expected anchor monitor DPI.";
            return false;
        }

        if (windowDpi != _expectedAnchorDpi)
        {
            mismatchReason = $"GetDpiForWindow ({windowDpi}) != expected anchor DPI ({_expectedAnchorDpi}).";
            return false;
        }

        if (Math.Abs(renderDpi - _expectedAnchorDpi) > 0.5)
        {
            mismatchReason = $"RenderScaling*96 ({renderDpi:0.##}) != expected anchor DPI ({_expectedAnchorDpi}).";
            return false;
        }

        DrawingRectangle expected = _request.ScreenBounds;
        if (Math.Abs(clientOrigin.X - expected.X) > 1 || Math.Abs(clientOrigin.Y - expected.Y) > 1 ||
            Math.Abs(clientSize.Width - expected.Width) > 1 || Math.Abs(clientSize.Height - expected.Height) > 1)
        {
            mismatchReason = $"Physical client rect ({clientOrigin.X},{clientOrigin.Y} {clientSize.Width}x{clientSize.Height}) != ScreenBounds ({expected.X},{expected.Y} {expected.Width}x{expected.Height}).";
            return false;
        }

        return true;
    }

    private void RejectGeometryForRetry(string? reason)
    {
        if (_disposed || _geometryRejected)
        {
            return;
        }

        DebugHelper.WriteLine($"Region capture geometry check rejected overlay (canRetry={_canRetryGeometryMismatch}): {reason}");
        AllowReuse = false;
        _geometryRejected = true;
        _geometryVerified = false;
        _keyboardInputEnabled = false;
        _keysHeldAtOpen.Clear();
        _closing = true;
        RegionCaptureIntegration.NotifyWindowClosing(this, triggeredByEscape: false);
        _pendingResult = null;
        _retryRequested = _canRetryGeometryMismatch;
        _preserveRequestResourcesForRetry = _canRetryGeometryMismatch;
        ReleaseCursorClip();
        Interlocked.Increment(ref _sessionGeneration);
        if (_anchoredHandle != IntPtr.Zero)
        {
            WindowGeometryLog.DetachAndFreeze(_anchoredHandle);
        }
        BeginRetireAndClose();
    }

    private async Task LoadWindowRegionsAsync(MainViewModel? expectedViewModel, long expectedGeneration)
    {
        if (_request == null || !_request.RegionCaptureOptions.DetectWindows || !IsActiveSession(expectedViewModel) || _geometryRejected)
        {
            return;
        }

        try
        {
            IntPtr ignoredHandle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            WindowsRectangleList windows = new WindowsRectangleList
            {
                IncludeChildWindows = _request.RegionCaptureOptions.DetectControls,
                Timeout = 5000
            };

            if (ignoredHandle != IntPtr.Zero)
            {
                windows.IgnoreHandleList.Add(ignoredHandle);
            }

            IReadOnlyList<SimpleWindowInfo> result = await Task.Run(windows.GetWindowInfoList);
            if (expectedGeneration == Volatile.Read(ref _sessionGeneration) && IsActiveSession(expectedViewModel) && _geometryVerified && !_geometryRejected)
            {
                _windows = result;
                UpdateHover(_lastPointerPoint);
            }
        }
        catch (Exception ex)
        {
            if (expectedGeneration == Volatile.Read(ref _sessionGeneration) && IsActiveSession(expectedViewModel) && !_geometryRejected)
            {
                DebugHelper.WriteException(ex);
            }
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ActiveTool))
        {
            ActivateAnnotationTool();
        }
    }

    private void OnAnnotationToolSelected(object? sender, EditorTool tool)
    {
        ActivateAnnotationTool();
    }

    private void OnHostToolbarItemRequested(object? sender, string id)
    {
        if (!IsGeometryInputAllowed)
        {
            return;
        }

        if (RegionCaptureToolbar.GetRegionShape(id) is RegionShape shape)
        {
            ActivateRegionTool(shape);
        }
    }

    /// <summary>Switches to the region tool, selecting <paramref name="shape"/> or else the last used shape.</summary>
    private void ActivateRegionTool(RegionShape? shape = null)
    {
        if (!IsGeometryInputAllowed)
        {
            return;
        }
        if (shape.HasValue && shape.Value != _regionShape &&
            _interaction is RegionInteraction.Creating or RegionInteraction.PendingHover)
        {
            ClearSelection();
        }

        _regionShape = shape ?? _regionShape;
        _regionOverlay.HoverShape = _regionShape == RegionShape.Ellipse ? RegionShape.Ellipse : RegionShape.Rectangle;
        _regionToolActive = true;
        _regionInputSurface.IsVisible = true;
        _regionInputSurface.IsHitTestVisible = true;
        _regionOverlay.IsVisible = true;
        _regionOverlay.ShowCursorCrosshair = _request?.RegionCaptureOptions.ShowScreenCrosshair == true;
        SetRegionResizeNodesVisible(!IsQuickCapture && CanResizeSelection());
        _viewModel?.SetHostToolbarToolsActive(false);
        _viewModel?.SetActiveHostToolbarItem(RegionCaptureToolbar.GetItemId(_regionShape));
        _hostToolbarInDefaultRectangleState = _regionShape == RegionShape.Rectangle;
        _annotationToolbar.ShowToolOptions = false;
        _editorWorkspace.CancelActiveInteractionOrSelection();
        _regionInputSurface.Cursor = CursorAssetLoader.GetCrosshairCursor(_cursorScaling);
        bool showMagnifier = IsMagnifierShown;
        bool showInfo = _request?.RegionCaptureOptions.ShowInfo == true;
        _magnifierView.IsVisible = showMagnifier;
        _pointerInfoPanel.IsVisible = showInfo;
        _magnifierPanel.IsVisible = showMagnifier || showInfo;
        UpdateHover(_lastPointerPoint);
        UpdateHud(_lastPointerPoint);
        _regionInputSurface.Focus();
    }

    private void ActivateAnnotationTool()
    {
        if (!IsGeometryInputAllowed || _request?.EnableAnnotations != true)
        {
            return;
        }

        if (_gpuSnapshot != null && !_editorWorkspace.HasCpuWorkspaceImage)
        {
            if (!_editorWorkspace.EnsureCpuWorkspaceImage())
            {
                CancelCapture("the picture could not be read for annotations");
                return;
            }
        }
        else if (!_cursorPromotedToAnnotation && _pendingCursorBitmap != null)
        {
            PromotePendingCursorToAnnotation();
        }

        _regionToolActive = false;
        SetInteraction(RegionInteraction.None);
        bool showSelection = !IsQuickCapture && HasAnyRegion();
        _regionInputSurface.IsVisible = showSelection;
        _regionInputSurface.IsHitTestVisible = false;
        _regionOverlay.IsVisible = showSelection;
        _regionOverlay.ShowCursorCrosshair = false;
        SetRegionResizeNodesVisible(false);
        _regionOverlay.HoverRectangle = default;
        _hoverCandidate = null;
        _viewModel?.SetActiveHostToolbarItem(null);
        _viewModel?.SetHostToolbarToolsActive(true);
        _hostToolbarInDefaultRectangleState = false;
        _annotationToolbar.ShowToolOptions = true;
        _magnifierPanel.IsVisible = false;
        _selectionInfoPanel.IsVisible = false;
        _editorWorkspace.Focus();
    }

    private void OnRegionPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsGeometryInputAllowed || _request == null || !_regionToolActive)
        {
            return;
        }

        Point point = ClampPoint(e.GetPosition(_regionInputSurface));
        _lastPointerPoint = point;
        PointerPointProperties properties = e.GetCurrentPoint(_regionInputSurface).Properties;

        if (TryCancelRegionCreation(e, point))
        {
            return;
        }

        if (properties.PointerUpdateKind == PointerUpdateKind.RightButtonPressed)
        {
            e.Handled = true;
            return;
        }

        if (properties.IsMiddleButtonPressed)
        {
            RunCaptureAction(_request.RegionCaptureOptions.RegionCaptureActionMiddleClick, "middle click");
            e.Handled = true;
            return;
        }

        if (properties.IsXButton1Pressed)
        {
            RunCaptureAction(_request.RegionCaptureOptions.RegionCaptureActionX1Click, "mouse button 4 click");
            e.Handled = true;
            return;
        }

        if (properties.IsXButton2Pressed)
        {
            RunCaptureAction(_request.RegionCaptureOptions.RegionCaptureActionX2Click, "mouse button 5 click");
            e.Handled = true;
            return;
        }

        if (properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
        {
            return;
        }

        // Prewarm reusable subrect staging texture only once the user initiates a left-click region action, avoiding
        // eager 1080p staging commit (~8 MB) on ESC-cancelled overlay opens or non-left button clicks.
        _request.GpuSnapshot?.PrewarmSubrectStagingAsync();

        if (e.ClickCount >= 2 && IsPointInAnyRegion(point))
        {
            CompleteSelection("double-click in a region");
            e.Handled = true;
            return;
        }

        _pressPoint = point;
        _interactionStartRegion = _regionOverlay.Selection;
        _resizeNode = SelectionResizeNode.TryGetKind((e.Source as Control)?.Tag, out SelectionResizeNodeKind resizeNode)
            ? resizeNode
            : null;

        if (_resizeNode.HasValue)
        {
            SetInteraction(RegionInteraction.Resizing);
            ResizeSelection(point);
        }
        else if (HasValidSelection() && _regionOverlay.Selection.Contains(point))
        {
            SetInteraction(RegionInteraction.Moving);
        }
        else if (FindRegionAt(point) is int regionIndex and >= 0)
        {
            // Multi region mode: pressing an added region makes it the one being edited.
            CaptureRegion region = _regions[regionIndex];
            _regions.RemoveAt(regionIndex);
            AddSelectionToRegions();
            _regionOverlay.Regions = [.. _regions];
            SetSelection(region, null);
            _interactionStartRegion = region;
            SetInteraction(RegionInteraction.Moving);
        }
        else if (RegionSelectionOverlay.IsValid(_regionOverlay.HoverRectangle))
        {
            AddSelectionToRegions();
            SetSelection(new CaptureRegion(_regionOverlay.HoverShape, _regionOverlay.HoverRectangle), _hoverCandidate);
            _interactionStartRegion = _regionOverlay.Selection;
            SetInteraction(RegionInteraction.PendingHover);
        }
        else
        {
            AddSelectionToRegions();

            if (_regionShape == RegionShape.Freehand)
            {
                _freehandPoints = [point];
                _isFreehandStraightLine = false;
                SetSelection(new CaptureRegion(RegionShape.Freehand, default, _freehandPoints), null);
            }
            else
            {
                SetSelection(new CaptureRegion(_regionShape, default), null);
            }

            SetInteraction(RegionInteraction.Creating);
        }

        if (_interaction is RegionInteraction.Creating or RegionInteraction.PendingHover)
        {
            _lastCreationPoint = point;
            _isMovingSelectionDuringCreation = false;
            _wasControlHeldDuringCreation = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        }

        SetRegionResizeNodesVisible(false);
        if (_interaction is RegionInteraction.Moving or RegionInteraction.Resizing)
        {
            _regionInputSurface.Cursor = CursorAssetLoader.GetClosedHandCursor(_cursorScaling);
        }
        e.Pointer.Capture(_regionInputSurface);
        e.Handled = true;
    }

    private void OnRegionPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!IsGeometryInputAllowed || _request == null || !_regionToolActive)
        {
            return;
        }

        Point point = ClampPoint(e.GetPosition(_regionInputSurface));
        _lastPointerPoint = point;

        if (TryCancelRegionCreation(e, point))
        {
            return;
        }

        if (TryHandleRightButtonRelease(e))
        {
            return;
        }

        UpdateHud(point);

        switch (_interaction)
        {
            case RegionInteraction.None:
                UpdateHover(point);
                break;
            case RegionInteraction.PendingHover:
                if (Distance(_pressPoint, point) >= 4)
                {
                    SetInteraction(RegionInteraction.Creating);
                    _selectedCandidate = null;
                    SetSelection(new CaptureRegion(_regionOverlay.HoverShape, default), null);
                    UpdateSelectionDuringCreation(point, e.KeyModifiers);
                }
                break;
            case RegionInteraction.Creating when _freehandPoints != null:
                AddFreehandPoint(point, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                break;
            case RegionInteraction.Creating:
                UpdateSelectionDuringCreation(point, e.KeyModifiers);
                break;
            case RegionInteraction.Moving:
                MoveSelection(point.X - _pressPoint.X, point.Y - _pressPoint.Y, _interactionStartRegion);
                break;
            case RegionInteraction.Resizing:
                ResizeSelection(point);
                break;
        }

        e.Handled = true;
    }

    private void OnRegionPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!IsGeometryInputAllowed || _request == null || !_regionToolActive)
        {
            return;
        }

        Point point = ClampPoint(e.GetPosition(_regionInputSurface));
        _lastPointerPoint = point;

        if (TryCancelRegionCreation(e, point))
        {
            return;
        }

        PointerPointProperties properties = e.GetCurrentPoint(_regionInputSurface).Properties;
        PointerUpdateKind updateKind = properties.PointerUpdateKind;
        if (TryHandleRightButtonRelease(e))
        {
            return;
        }

        if (_interaction == RegionInteraction.None)
        {
            if (updateKind == PointerUpdateKind.LeftButtonReleased && !properties.IsRightButtonPressed)
            {
                _suppressNextRightButtonReleaseAction = false;
            }

            return;
        }

        if (updateKind != PointerUpdateKind.LeftButtonReleased)
        {
            return;
        }

        e.Pointer.Capture(null);
        SetInteraction(RegionInteraction.None);
        _resizeNode = null;
        _regionInputSurface.Cursor = CursorAssetLoader.GetCrosshairCursor(_cursorScaling);
        ResetCreationModifiers();

        if (_freehandPoints != null)
        {
            SetSelection(_regionOverlay.Selection with { Points = _freehandPoints.ToArray() }, null);
            _freehandPoints = null;
        }

        if (!HasValidSelection())
        {
            if (RegionSelectionOverlay.IsValid(_regionOverlay.HoverRectangle))
            {
                SetSelection(new CaptureRegion(_regionOverlay.HoverShape, _regionOverlay.HoverRectangle), _hoverCandidate);
            }
            else
            {
                ClearSelection();
            }
        }

        if (HasValidSelection() && IsQuickCapture)
        {
            Complete([_regionOverlay.Selection], "mouse released");
        }
        else
        {
            SetRegionResizeNodesVisible(CanResizeSelection());
            UpdateHover(_lastPointerPoint);
            UpdateHud(_lastPointerPoint);
        }

        e.Handled = true;
    }

    private bool TryCancelRegionCreation(PointerEventArgs e, Point point)
    {
        PointerUpdateKind updateKind = e.GetCurrentPoint(_regionInputSurface).Properties.PointerUpdateKind;
        if (updateKind is not PointerUpdateKind.RightButtonPressed and not PointerUpdateKind.RightButtonReleased ||
            _interaction is not (RegionInteraction.Creating or RegionInteraction.PendingHover))
        {
            return false;
        }

        _suppressNextRightButtonReleaseAction = updateKind == PointerUpdateKind.RightButtonPressed;
        e.Pointer.Capture(null);
        ClearSelection();
        UpdateHud(point);
        e.Handled = true;
        return true;
    }

    private bool TryHandleRightButtonRelease(PointerEventArgs e)
    {
        if (e.GetCurrentPoint(_regionInputSurface).Properties.PointerUpdateKind != PointerUpdateKind.RightButtonReleased)
        {
            return false;
        }

        if (_suppressNextRightButtonReleaseAction)
        {
            _suppressNextRightButtonReleaseAction = false;
        }
        else if (_request != null)
        {
            RunCaptureAction(_request.RegionCaptureOptions.RegionCaptureActionRightClick, "right click");
        }

        e.Handled = true;
        return true;
    }

    private bool IsMagnifierShown => _request?.RegionCaptureOptions.ShowMagnifier == true && !_magnifierHiddenByWheel;

    private void OnRegionPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!IsGeometryInputAllowed || _request == null || !_regionToolActive)
        {
            return;
        }

        e.Handled = true;

        // Horizontal-only wheel events have no vertical direction.
        int direction = Math.Sign(e.Delta.Y);
        if (direction == 0)
        {
            return;
        }

        RegionCaptureOptions options = _request.RegionCaptureOptions;
        bool scrollUp = direction > 0;

        // A magnifier turned off in task settings stays off.
        if (!options.ShowMagnifier)
        {
            return;
        }

        if (_magnifierHiddenByWheel)
        {
            // A magnifier scrolled away comes back on scroll up, at the zoom and size it had before it was hidden.
            if (scrollUp)
            {
                _magnifierHiddenByWheel = false;
                RecreateMagnifierBitmap();
                UpdateHud(_lastPointerPoint);
            }

            return;
        }

        RegionCaptureMagnifierScrollAction action = options.MagnifierScrollAction;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            action = action == RegionCaptureMagnifierScrollAction.Zoom
                ? RegionCaptureMagnifierScrollAction.Resize
                : RegionCaptureMagnifierScrollAction.Zoom;
        }

        if (action == RegionCaptureMagnifierScrollAction.Resize)
        {
            ResizeMagnifier(scrollUp);
        }
        else
        {
            ZoomMagnifier(scrollUp);
        }

        UpdateHud(_lastPointerPoint);
    }

    // Keeps the magnifier the same size and changes how many pixels it shows.
    private void ZoomMagnifier(bool zoomIn)
    {
        RegionCaptureOptions options = _request!.RegionCaptureOptions;
        options.MagnifierPixelCount = NormalizeMagnifierPixelCount(
            NormalizeMagnifierPixelCount(options.MagnifierPixelCount) + (zoomIn ? -2 : 2));
        RecreateMagnifierBitmap();
    }

    // Keeps each magnified pixel the same size and grows or shrinks the magnifier around more or fewer pixels.
    // Shrinking past the smallest size hides the magnifier.
    private void ResizeMagnifier(bool grow)
    {
        RegionCaptureOptions options = _request!.RegionCaptureOptions;
        int currentSize = Math.Clamp(options.MagnifierSize,
            RegionCaptureOptions.MagnifierSizeMinimum,
            RegionCaptureOptions.MagnifierSizeMaximum);
        int currentCount = NormalizeMagnifierPixelCount(options.MagnifierPixelCount);
        int count = currentCount + (grow ? 2 : -2);
        int size = (int)Math.Round((double)currentSize / currentCount * count);

        if (size < RegionCaptureOptions.MagnifierSizeMinimum && currentSize == RegionCaptureOptions.MagnifierSizeMinimum)
        {
            _magnifierHiddenByWheel = true;
            return;
        }

        size = Math.Clamp(size, RegionCaptureOptions.MagnifierSizeMinimum, RegionCaptureOptions.MagnifierSizeMaximum);
        if (size == currentSize)
        {
            return;
        }

        // Past the pixel count limits the frame still resizes, and the pixels scale with it.
        options.MagnifierSize = size;
        options.MagnifierPixelCount = Math.Clamp(count,
            RegionCaptureOptions.MagnifierPixelCountMinimum,
            RegionCaptureOptions.MagnifierPixelCountMaximum);
        ApplyMagnifierShape();
        RecreateMagnifierBitmap();
        _magnifierPanel.UpdateLayout();
    }

    private void UpdateToolbarPosition(PixelPoint desktopPoint)
    {
        if (_request == null)
        {
            return;
        }

        double scale = GetToolbarScale();
        DrawingPoint saved = _request.RegionCaptureOptions.ToolbarPosition;
        if (!saved.IsEmpty)
        {
            PixelPoint savedPoint = new(saved.X, saved.Y);
            if (Screens.All.Any(screen => screen.Bounds.Contains(savedPoint)))
            {
                SetCaptureToolbarAnchor(
                    (saved.X - _request.ScreenBounds.X) / scale,
                    (saved.Y - _request.ScreenBounds.Y) / scale);
                return;
            }
        }

        Screen? screen = Screens.ScreenFromPoint(desktopPoint);
        if (screen == null)
        {
            return;
        }

        _captureToolbarScreenBounds = screen.Bounds;
        double monitorCenterX = screen.Bounds.X - _request.ScreenBounds.X + screen.Bounds.Width / 2d;
        double monitorTop = screen.Bounds.Y - _request.ScreenBounds.Y;
        SetCaptureToolbarAnchor(monitorCenterX / scale, monitorTop / scale);
    }

    /// <summary>
    /// For display diagnostics: where the toolbar and magnifier should be against where Avalonia put them, and where they
    /// land if the window's Windows DPI is used instead of Avalonia's render scaling.
    /// </summary>
    private IEnumerable<WindowGeometryCheck> GetGeometryChecks()
    {
        if (_request == null)
        {
            yield break;
        }

        IntPtr handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        DrawingRectangle windowBounds = NativeMethods.GetWindowRect(handle);
        double windowsScaling = WindowGeometryLog.GetWindowScaling(handle) ?? GetWindowScaling();
        DrawingPoint cursor = CaptureHelpers.GetCursorPosition();

        DrawingPoint ToScreen(Point point, double scaling) => new(
            windowBounds.X + (int)Math.Round(point.X * scaling),
            windowBounds.Y + (int)Math.Round(point.Y * scaling));

        if (_captureToolbar.IsVisible && _captureToolbar.TranslatePoint(new Point(_captureToolbar.Bounds.Width / 2, 0), this) is Point toolbarTop)
        {
            DrawingPoint saved = _request.RegionCaptureOptions.ToolbarPosition;
            Screen? screen = Screens.ScreenFromPoint(new PixelPoint(cursor.X, cursor.Y));
            DrawingPoint expected = !saved.IsEmpty ? saved :
                screen != null ? new DrawingPoint(screen.Bounds.X + screen.Bounds.Width / 2, screen.Bounds.Y) : cursor;

            // The toolbar sits a margin below the monitor's top edge, so only its horizontal centre is compared.
            yield return new WindowGeometryCheck("Toolbar centre (Avalonia scaling)", expected, ToScreen(toolbarTop, GetWindowScaling()), CompareY: false);
            yield return new WindowGeometryCheck("Toolbar centre (Windows DPI)", expected, ToScreen(toolbarTop, windowsScaling), CompareY: false);
        }

        if (_magnifierPanel.IsVisible && _magnifierPanel.TranslatePoint(default, this) is Point magnifier)
        {
            // The magnifier is drawn beside the cursor on purpose, so this is reported but not compared.
            yield return new WindowGeometryCheck("Magnifier corner vs cursor", cursor, ToScreen(magnifier, GetWindowScaling()),
                CompareX: false, CompareY: false);
        }
    }

    private double GetToolbarScale()
    {
        return GetWindowScaling();
    }

    private double GetWindowScaling()
    {
        return double.IsFinite(RenderScaling) && RenderScaling > 0 ? RenderScaling : 1;
    }

    /// <summary>Scaling of the monitor at the given desktop point, or of the window when the point is not on a monitor.</summary>
    private double GetMonitorScaling(PixelPoint desktopPoint)
    {
        double scaling = Screens.ScreenFromPoint(desktopPoint)?.Scaling ?? 0;
        return double.IsFinite(scaling) && scaling > 0 ? scaling : GetWindowScaling();
    }

    private double GetMonitorScaling(Point imagePoint)
    {
        return _request == null
            ? GetWindowScaling()
            : GetMonitorScaling(new PixelPoint(
                _request.ScreenBounds.X + (int)Math.Floor(imagePoint.X),
                _request.ScreenBounds.Y + (int)Math.Floor(imagePoint.Y)));
    }

    /// <summary>
    /// The overlay is one window across all monitors, so Windows gives it a single scaling, from the monitor it
    /// overlaps most (see ConfigureInitialPixelBounds). The toolbar, magnifier and info labels are scaled by
    /// this factor so they match the scaling of the monitor they are shown on in mixed DPI setups.
    /// </summary>
    private double GetMonitorScaleFactor(PixelPoint desktopPoint)
    {
        return GetMonitorScaling(desktopPoint) / GetWindowScaling();
    }

    private double GetMonitorScaleFactor(Point imagePoint)
    {
        return GetMonitorScaling(imagePoint) / GetWindowScaling();
    }

    /// <summary>Recreates the custom cursors when the pointer moves to a monitor with different scaling, so they keep their size.</summary>
    private void UpdateCursorScaling(Point imagePoint)
    {
        double scaling = GetMonitorScaling(imagePoint);
        if (Math.Abs(scaling - _cursorScaling) < 0.001)
        {
            return;
        }

        _cursorScaling = scaling;
        _regionInputSurface.Cursor = _interaction is RegionInteraction.Moving or RegionInteraction.Resizing
            ? CursorAssetLoader.GetClosedHandCursor(scaling)
            : CursorAssetLoader.GetCrosshairCursor(scaling);
        foreach (Border node in _regionResizeNodes.Values)
        {
            node.Cursor = CursorAssetLoader.GetOpenHandCursor(scaling);
        }
    }

    /// <summary>The toolbar is anchored by its top centre so it stays put when the options row changes its width.</summary>
    private void SetCaptureToolbarAnchor(double centerX, double top)
    {
        _captureToolbarCenterX = centerX;
        _captureToolbarTop = top;
        _positionedCaptureToolbarSize = default;

        if (_request != null)
        {
            double scaling = GetWindowScaling();
            _captureToolbarMonitorScale = GetMonitorScaleFactor(new PixelPoint(
                _request.ScreenBounds.X + (int)Math.Floor(centerX * scaling),
                _request.ScreenBounds.Y + (int)Math.Floor(top * scaling)));
            ApplyCaptureToolbarScale();
        }

        PositionCaptureToolbar();
    }

    private void OnCaptureToolbarLayoutUpdated(object? sender, EventArgs e)
    {
        UpdateCaptureToolbarScale();
        PositionCaptureToolbar();
    }

    /// <summary>
    /// Scales the whole toolbar so its buttons are the custom button size tall. The button is measured
    /// inside the scale transform, so its height stays unscaled and the scale settles after one pass.
    /// </summary>
    private void UpdateCaptureToolbarScale()
    {
        if (_request == null || !_request.RegionCaptureOptions.UseCustomToolbarButtonSize)
        {
            return;
        }

        double buttonHeight = GetToolbarButtonHeight();
        if (!double.IsFinite(buttonHeight) || buttonHeight <= 0)
        {
            return;
        }

        int buttonSize = Math.Clamp(_request.RegionCaptureOptions.ToolbarButtonSize,
            RegionCaptureOptions.ToolbarButtonSizeMinimum, RegionCaptureOptions.ToolbarButtonSizeMaximum);
        _captureToolbarScaleFactor = buttonSize / buttonHeight;
        ApplyCaptureToolbarScale();
    }

    /// <summary>Returns the unscaled height of the toolbar buttons, or 0 before the toolbar is laid out.</summary>
    private double GetToolbarButtonHeight()
    {
        return _annotationToolbar.GetVisualDescendants()
            .OfType<Button>()
            .FirstOrDefault(button => button.Classes.Contains("toolbar-button") && button.IsEffectivelyVisible)?
            .Bounds.Height ?? 0;
    }

    /// <summary>
    /// Ctrl + mouse wheel over the toolbar makes it bigger or smaller. It changes the toolbar button size
    /// option from task settings, so the size is kept for the next capture.
    /// </summary>
    private void OnCaptureToolbarPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!IsGeometryInputAllowed || _request == null || !e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.Delta.Y == 0)
        {
            return;
        }

        RegionCaptureOptions options = _request.RegionCaptureOptions;
        int currentSize = options.UseCustomToolbarButtonSize
            ? options.ToolbarButtonSize
            : (int)Math.Round(GetToolbarButtonHeight());
        int newSize = Math.Clamp(currentSize + (e.Delta.Y > 0 ? ToolbarButtonSizeWheelStep : -ToolbarButtonSizeWheelStep),
            RegionCaptureOptions.ToolbarButtonSizeMinimum, RegionCaptureOptions.ToolbarButtonSizeMaximum);

        options.UseCustomToolbarButtonSize = true;
        options.ToolbarButtonSize = newSize;
        UpdateCaptureToolbarScale();
        e.Handled = true;
    }

    /// <summary>Applies the custom button size together with the correction for the toolbar's monitor.</summary>
    private void ApplyCaptureToolbarScale()
    {
        double scale = _captureToolbarScaleFactor * _captureToolbarMonitorScale;
        if (Math.Abs(scale - _appliedCaptureToolbarScale) < 0.001)
        {
            return;
        }

        _appliedCaptureToolbarScale = scale;
        _captureToolbarScale.LayoutTransform = new ScaleTransform(scale, scale);
    }

    private void PositionCaptureToolbar()
    {
        if (!double.IsFinite(_captureToolbarCenterX) || !double.IsFinite(_captureToolbarTop))
        {
            return;
        }

        double toolbarWidth = _captureToolbar.Bounds.Width > 0
            ? _captureToolbar.Bounds.Width
            : _captureToolbar.DesiredSize.Width;
        double toolbarHeight = _captureToolbar.Bounds.Height > 0
            ? _captureToolbar.Bounds.Height
            : _captureToolbar.DesiredSize.Height;
        // The window can still be resizing right after it opens: with mixed DPI monitors Windows can change its
        // scaling after the first size was set. So also place the toolbar again when the window size changes,
        // otherwise it stays clamped to the old, smaller size, between two monitors.
        Size clientSize = ClientSize;
        if (!double.IsFinite(toolbarWidth) || toolbarWidth <= 0 ||
            (Math.Abs(toolbarWidth - _positionedCaptureToolbarSize.Width) < 0.01 &&
             Math.Abs(toolbarHeight - _positionedCaptureToolbarSize.Height) < 0.01 &&
             clientSize == _positionedCaptureToolbarClientSize))
        {
            return;
        }

        _positionedCaptureToolbarSize = new Size(toolbarWidth, toolbarHeight);
        _positionedCaptureToolbarClientSize = clientSize;
        double maxLeft = Math.Max(0, ClientSize.Width - toolbarWidth);
        double maxTop = Math.Max(0, ClientSize.Height - toolbarHeight);
        AvaloniaCanvas.SetLeft(_captureToolbar, Math.Clamp(_captureToolbarCenterX - toolbarWidth / 2d, 0, maxLeft));
        AvaloniaCanvas.SetTop(_captureToolbar, Math.Clamp(_captureToolbarTop, 0, maxTop));
    }

    private void OnToolbarDragHandlePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control handle || _request == null ||
            !e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed)
        {
            return;
        }

        e.Handled = true;

        if (e.ClickCount >= 2)
        {
            _draggingCaptureToolbar = false;
            _request.RegionCaptureOptions.ToolbarPosition = DrawingPoint.Empty;
            DrawingPoint cursorPosition = CaptureHelpers.GetCursorPosition();
            UpdateToolbarPosition(new PixelPoint(cursorPosition.X, cursorPosition.Y));
            return;
        }

        // Start from where the toolbar is drawn, which may be clamped inside the window.
        double left = AvaloniaCanvas.GetLeft(_captureToolbar);
        double top = AvaloniaCanvas.GetTop(_captureToolbar);
        if (!double.IsFinite(left) || !double.IsFinite(top))
        {
            return;
        }

        _captureToolbarCenterX = left + _captureToolbar.Bounds.Width / 2d;
        _captureToolbarTop = top;

        Point pointer = e.GetPosition(this);
        _captureToolbarDragOffset = new Point(pointer.X - _captureToolbarCenterX, pointer.Y - _captureToolbarTop);
        _draggingCaptureToolbar = true;
        e.Pointer.Capture(handle);
    }

    private void OnToolbarDragHandlePointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_draggingCaptureToolbar)
        {
            return;
        }

        Point pointer = e.GetPosition(this);
        SetCaptureToolbarAnchor(pointer.X - _captureToolbarDragOffset.X, pointer.Y - _captureToolbarDragOffset.Y);
        e.Handled = true;
    }

    private void OnToolbarDragHandlePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_draggingCaptureToolbar)
        {
            return;
        }

        e.Pointer.Capture(null);
        EndToolbarDrag();
        e.Handled = true;
    }

    private void OnToolbarDragHandlePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        EndToolbarDrag();
    }

    private void EndToolbarDrag()
    {
        if (!_draggingCaptureToolbar || _request == null)
        {
            return;
        }

        _draggingCaptureToolbar = false;

        // Save where the toolbar ended up after clamping, not where the pointer was released.
        double scale = GetToolbarScale();
        double centerX = AvaloniaCanvas.GetLeft(_captureToolbar) + _captureToolbar.Bounds.Width / 2d;
        double top = AvaloniaCanvas.GetTop(_captureToolbar);
        _captureToolbarCenterX = centerX;
        _captureToolbarTop = top;
        _request.RegionCaptureOptions.ToolbarPosition = new DrawingPoint(
            _request.ScreenBounds.X + (int)Math.Round(centerX * scale),
            _request.ScreenBounds.Y + (int)Math.Round(top * scale));
    }

    private void OnCaptureHostPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!IsGeometryInputAllowed)
        {
            e.Handled = true;
        }
    }

    private void OnCaptureHostTextInput(object? sender, TextInputEventArgs e)
    {
        if (!IsGeometryInputAllowed)
        {
            e.Handled = true;
        }
    }

    private void OnCaptureHostKeyDown(object? sender, KeyEventArgs e)
    {
        if (!IsGeometryInputAllowed)
        {
            if (e.Key != Key.Escape)
            {
                e.Handled = true;
            }
            return;
        }

        // Modifier keys alone are not an interaction, e.g. holding Shift while moving to another monitor; nor are the
        // key repeats of a key held since before the overlay opened.
        if (_keyboardInputEnabled && !_keysHeldAtOpen.Contains(e.Key) && e.Key is not (Key.LeftShift or Key.RightShift or
            Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin))
        {
            _captureToolbarFollowsPointer = false;
        }
    }

    private void OnCaptureHostKeyUpTunnel(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && (_suppressNextEscapeKeyUp || _closing || _pendingEscapeCancel))
        {
            _suppressNextEscapeKeyUp = false;
            e.Handled = true;
        }
    }

    private void OnCaptureHostKeyUpBubble(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _pendingEscapeCancel)
        {
            long generation = Volatile.Read(ref _sessionGeneration);
            e.Handled = true;
            Avalonia.Threading.Dispatcher.UIThread.Post(() => FinishPendingEscapeCancel(generation));
        }
    }

    private void FollowPointerWithCaptureToolbar(PointerEventArgs e)
    {
        // A position the user saved by dragging the toolbar always wins.
        if (!_captureToolbarFollowsPointer || _draggingCaptureToolbar || _request == null ||
            !_request.RegionCaptureOptions.ToolbarPosition.IsEmpty)
        {
            return;
        }

        double scale = GetToolbarScale();
        Point pointer = e.GetPosition(this);
        PixelPoint desktopPoint = new(
            _request.ScreenBounds.X + (int)Math.Round(pointer.X * scale),
            _request.ScreenBounds.Y + (int)Math.Round(pointer.Y * scale));
        if (!_captureToolbarScreenBounds.Contains(desktopPoint))
        {
            UpdateToolbarPosition(desktopPoint);
        }
    }

    private void OnCaptureHostPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsGeometryInputAllowed)
        {
            e.Handled = true;
            return;
        }

        if (!IsActive)
        {
            EnsureWindowFocusedAndForeground(focusInputSurface: _regionToolActive &&
                FocusManager?.GetFocusedElement() is not TextBox &&
                _viewModel?.IsModalOpen != true &&
                _viewModel?.IsEffectsPanelOpen != true);
        }

        _captureToolbarFollowsPointer = false;

        if (_regionToolActive || _closing || _request == null || !IsEditorWorkspaceSource(e.Source))
        {
            return;
        }

        PointerUpdateKind updateKind = e.GetCurrentPoint(_editorWorkspace).Properties.PointerUpdateKind;
        if (updateKind == PointerUpdateKind.MiddleButtonPressed)
        {
            if (_viewModel?.IsModalOpen == true || IsEditorNotificationSource(e.Source))
            {
                _annotationMiddleButtonPressed = false;
                return;
            }

            _annotationMiddleButtonPressed = true;
            e.Handled = true;
            RunAnnotationCaptureAction(
                _request.RegionCaptureOptions.RegionCaptureActionMiddleClick,
                e.GetPosition(_editorWorkspace),
                "middle click");
            return;
        }

        if (updateKind is PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton2Pressed)
        {
            if (_viewModel?.IsModalOpen == true || IsEditorNotificationSource(e.Source))
            {
                return;
            }

            e.Handled = true;
            RunAnnotationCaptureAction(
                updateKind == PointerUpdateKind.XButton1Pressed
                    ? _request.RegionCaptureOptions.RegionCaptureActionX1Click
                    : _request.RegionCaptureOptions.RegionCaptureActionX2Click,
                e.GetPosition(_editorWorkspace),
                updateKind == PointerUpdateKind.XButton1Pressed ? "mouse button 4 click" : "mouse button 5 click");
            return;
        }

        if (updateKind == PointerUpdateKind.RightButtonPressed)
        {
            if (_viewModel?.IsModalOpen == true || IsEditorNotificationSource(e.Source))
            {
                _annotationRightButtonPressed = false;
                return;
            }

            _annotationRightButtonPressed = true;
            e.Handled = true;
        }
    }

    private void OnCaptureHostPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!IsGeometryInputAllowed)
        {
            e.Handled = true;
            return;
        }

        FollowPointerWithCaptureToolbar(e);

        if (!_annotationMiddleButtonPressed)
        {
            return;
        }

        if (!e.GetCurrentPoint(this).Properties.IsMiddleButtonPressed)
        {
            _annotationMiddleButtonPressed = false;
            return;
        }

        e.Handled = true;
    }

    private void OnCaptureHostPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!IsGeometryInputAllowed)
        {
            e.Handled = true;
            return;
        }

        if (_annotationMiddleButtonPressed &&
            e.GetCurrentPoint(this).Properties.PointerUpdateKind == PointerUpdateKind.MiddleButtonReleased)
        {
            _annotationMiddleButtonPressed = false;
            e.Handled = true;
            return;
        }

        if (!_annotationRightButtonPressed || _regionToolActive || _closing || _request == null)
        {
            return;
        }

        if (e.GetCurrentPoint(_editorWorkspace).Properties.PointerUpdateKind != PointerUpdateKind.RightButtonReleased)
        {
            return;
        }

        _annotationRightButtonPressed = false;
        RunAnnotationCaptureAction(
            _request.RegionCaptureOptions.RegionCaptureActionRightClick,
            e.GetPosition(_editorWorkspace),
            "right click");
        e.Handled = true;
    }

    private bool IsEditorWorkspaceSource(object? source)
    {
        Visual? visual = source as Visual;
        while (visual != null)
        {
            if (ReferenceEquals(visual, _editorWorkspace))
            {
                return true;
            }

            visual = visual.GetVisualParent();
        }

        return false;
    }

    private static bool IsEditorNotificationSource(object? source)
    {
        Visual? visual = source as Visual;
        while (visual != null)
        {
            if (visual is Control { Name: "EditorNotificationHost" })
            {
                return true;
            }

            visual = visual.GetVisualParent();
        }

        return false;
    }

    // button names the mouse button for the log, e.g. "right click".
    private void RunAnnotationCaptureAction(RegionCaptureAction action, Point workspacePoint, string button)
    {
        if (_request == null)
        {
            return;
        }

        if (action == RegionCaptureAction.RemoveShapeCancelCapture)
        {
            if (!_editorWorkspace.DeleteWorkspaceAnnotationAt(workspacePoint))
            {
                CancelCapture($"{button} ({action}) with no shape under the pointer");
            }
        }
        else if (action == RegionCaptureAction.RemoveShape)
        {
            _editorWorkspace.DeleteWorkspaceAnnotationAt(workspacePoint);
        }
        else
        {
            RunCaptureAction(action, button);
        }
    }

    private void UpdateHover(Point imagePoint)
    {
        UpdateHoverRectangle(imagePoint);

        // The size label also covers the hovered window, so refresh it whenever the hover changes.
        UpdateSelectionInfo();
    }

    private void UpdateHoverRectangle(Point imagePoint)
    {
        bool hoverBlocked = IsMultiRegionMode ? IsPointInAnyRegion(imagePoint) : HasValidSelection();
        if (_request == null || hoverBlocked || _interaction != RegionInteraction.None ||
            _regionShape == RegionShape.Freehand)
        {
            _regionOverlay.HoverRectangle = default;
            _hoverCandidate = null;
            return;
        }

        double screenX = _request.ScreenBounds.X + Math.Round(imagePoint.X);
        double screenY = _request.ScreenBounds.Y + Math.Round(imagePoint.Y);
        SimpleWindowInfo? candidate = _windows.FirstOrDefault(window =>
            ContainsPoint(window.Rectangle, screenX, screenY));

        if (candidate == null)
        {
            _hoverCandidate = null;
            _regionOverlay.HoverRectangle = default;
            return;
        }

        DrawingRectangle candidateRectangle = candidate.Rectangle;
        double candidateLeft = (double)candidateRectangle.X - _request.ScreenBounds.X;
        double candidateTop = (double)candidateRectangle.Y - _request.ScreenBounds.Y;
        double left = Math.Max(0, candidateLeft);
        double top = Math.Max(0, candidateTop);
        double right = Math.Min(_imageWidth, candidateLeft + candidateRectangle.Width);
        double bottom = Math.Min(_imageHeight, candidateTop + candidateRectangle.Height);
        Rect hover = right > left && bottom > top
            ? new Rect(left, top, right - left, bottom - top)
            : default;

        _hoverCandidate = RegionSelectionOverlay.IsValid(hover) ? candidate : null;
        _regionOverlay.HoverRectangle = hover;
    }

    private static bool ContainsPoint(DrawingRectangle rectangle, double x, double y)
    {
        return rectangle.Width > 0 && rectangle.Height > 0 &&
            x >= rectangle.X && y >= rectangle.Y &&
            x < (double)rectangle.X + rectangle.Width &&
            y < (double)rectangle.Y + rectangle.Height;
    }

    /// <summary>Sets the bounds of the rectangle or ellipse selection.</summary>
    private void SetSelection(Rect rectangle, SimpleWindowInfo? candidate)
    {
        SetSelection(_regionOverlay.Selection with { Bounds = rectangle }, candidate);
    }

    private void SetSelection(CaptureRegion region, SimpleWindowInfo? candidate)
    {
        _regionOverlay.Selection = region with
        {
            Bounds = RegionSelectionOverlay.Intersect(
                region.Bounds,
                new Rect(0, 0, GetImageSize().Width, GetImageSize().Height))
        };
        _selectedCandidate = candidate;
        if (_regionResizeNodeCanvas.IsVisible)
        {
            UpdateRegionResizeNodePositions();
        }
        UpdateSelectionInfo();
    }

    private void SetInteraction(RegionInteraction interaction)
    {
        _interaction = interaction;
        _regionOverlay.IsSelectionPending = interaction == RegionInteraction.PendingHover;
        _regionOverlay.ShowHoverWithSelection = interaction == RegionInteraction.None && IsMultiRegionMode;
    }

    private void ClearSelection()
    {
        SetInteraction(RegionInteraction.None);
        ResetCreationModifiers();
        _selectedCandidate = null;
        _freehandPoints = null;
        _regionOverlay.Selection = default;
        SetRegionResizeNodesVisible(false);
        _selectionInfoPanel.IsVisible = false;
        UpdateHover(_lastPointerPoint);
    }

    private void MoveSelection(double dx, double dy, CaptureRegion source)
    {
        Size bounds = GetImageSize();
        Rect rectangle = source.Bounds;
        double x = Math.Clamp(rectangle.X + dx, 0, Math.Max(0, bounds.Width - rectangle.Width));
        double y = Math.Clamp(rectangle.Y + dy, 0, Math.Max(0, bounds.Height - rectangle.Height));
        SetSelection(source.Offset(x - rectangle.X, y - rectangle.Y), null);
    }

    // While Shift is held the region stops following the pointer and draws one straight edge
    // from its last point to the pointer instead, as in ShareX 21.
    private void AddFreehandPoint(Point point, bool straightLine)
    {
        if (_freehandPoints == null || (_freehandPoints.Count > 0 && _freehandPoints[^1] == point))
        {
            return;
        }

        if (straightLine && _isFreehandStraightLine)
        {
            _freehandPoints[^1] = point;
        }
        else
        {
            _freehandPoints.Add(point);
        }

        _isFreehandStraightLine = straightLine;
        SetSelection(new CaptureRegion(RegionShape.Freehand, CaptureRegion.GetBounds(_freehandPoints), _freehandPoints), null);
    }

    private void UpdateSelectionDuringCreation(Point point, KeyModifiers modifiers)
    {
        if (_freehandPoints != null)
        {
            return;
        }

        bool controlHeld = modifiers.HasFlag(KeyModifiers.Control);
        if (!controlHeld)
        {
            _isMovingSelectionDuringCreation = false;
        }
        else if (RegionSelectionOverlay.IsValid(_regionOverlay.SelectionRectangle) &&
            (_isMovingSelectionDuringCreation || !_wasControlHeldDuringCreation))
        {
            MoveSelectionDuringCreation(point);
            _isMovingSelectionDuringCreation = true;
            _lastCreationPoint = point;
            _wasControlHeldDuringCreation = true;
            return;
        }

        bool constrainToSquare = modifiers.HasFlag(KeyModifiers.Shift);
        SetSelection(CreateSelectionRectangle(_pressPoint, point, GetImageSize(), constrainToSquare), null);
        _lastCreationPoint = point;
        _wasControlHeldDuringCreation = controlHeld;
    }

    private void MoveSelectionDuringCreation(Point point)
    {
        Rect before = _regionOverlay.SelectionRectangle;
        MoveSelection(point.X - _lastCreationPoint.X, point.Y - _lastCreationPoint.Y, _regionOverlay.Selection);
        Rect after = _regionOverlay.SelectionRectangle;
        _pressPoint = ClampPoint(new Point(
            _pressPoint.X + after.X - before.X,
            _pressPoint.Y + after.Y - before.Y));
    }

    private static Rect CreateSelectionRectangle(Point first, Point second, Size bounds, bool constrainToSquare)
    {
        if (!constrainToSquare)
        {
            return RegionSelectionOverlay.CreatePixelRectangle(first, second, bounds);
        }

        double deltaX = second.X - first.X;
        double deltaY = second.Y - first.Y;
        double side = Math.Max(Math.Abs(deltaX), Math.Abs(deltaY));
        double availableWidth = deltaX < 0 ? first.X : bounds.Width - 1 - first.X;
        double availableHeight = deltaY < 0 ? first.Y : bounds.Height - 1 - first.Y;
        side = Math.Max(0, Math.Min(side, Math.Min(availableWidth, availableHeight)));

        Point constrained = new(
            first.X + (deltaX < 0 ? -side : side),
            first.Y + (deltaY < 0 ? -side : side));
        return RegionSelectionOverlay.CreatePixelRectangle(first, constrained, bounds);
    }

    private void ResetCreationModifiers()
    {
        _isMovingSelectionDuringCreation = false;
        _wasControlHeldDuringCreation = false;
    }

    private void ResizeSelection(Point point)
    {
        if (!_resizeNode.HasValue)
        {
            return;
        }

        Rect start = _interactionStartRegion.Bounds;
        Vector delta = point - SelectionResizeNode.GetPosition(start, _resizeNode.Value);
        Rect resized = SelectionResizeNode.Resize(start, _resizeNode.Value, delta);
        SetSelection(resized, null);
    }

    private void UpdateHud(Point imagePoint)
    {
        if (_request == null)
        {
            return;
        }

        _regionOverlay.CursorPosition = imagePoint;
        UpdateCursorScaling(imagePoint);

        bool showMagnifier = IsMagnifierShown;
        bool showInfo = _request.RegionCaptureOptions.ShowInfo;

        if (showMagnifier || showInfo)
        {
            if (showMagnifier)
            {
                UpdateMagnifier(imagePoint);
            }

            _magnifierView.IsVisible = showMagnifier;
            _pointerInfoPanel.IsVisible = showInfo;
            _magnifierPanel.IsVisible = true;
            _pointerInfoText.Text = GetPointerInfoText(imagePoint);

            double scale = Math.Max(1, RenderScaling);
            Point pointer = new Point(imagePoint.X / scale, imagePoint.Y / scale);
            double monitorScale = GetMonitorScaleFactor(imagePoint);
            _magnifierScale.ScaleX = monitorScale;
            _magnifierScale.ScaleY = monitorScale;
            PositionPanelNearPointer(_magnifierPanel, pointer, 18, GetMonitorBounds(imagePoint), monitorScale);
            _magnifierPanel.InvalidateVisual();
        }
        else
        {
            _magnifierPanel.IsVisible = false;
        }

        UpdateSelectionInfo();
    }

    private string GetPointerInfoText(Point imagePoint)
    {
        if (_request == null)
        {
            return string.Empty;
        }

        int imageX = Math.Clamp((int)Math.Round(imagePoint.X), 0, _imageWidth - 1);
        int imageY = Math.Clamp((int)Math.Round(imagePoint.Y), 0, _imageHeight - 1);
        DrawingPoint screenPosition = new(
            _request.ScreenBounds.X + imageX,
            _request.ScreenBounds.Y + imageY);

        RegionCaptureOptions options = _request.RegionCaptureOptions;
        if (options.UseCustomInfoText)
        {
            SKColor pixel = SampleWorkspacePixel(imageX, imageY);
            DrawingColor color = DrawingColor.FromArgb(pixel.Alpha, pixel.Red, pixel.Green, pixel.Blue);

            if (!string.IsNullOrEmpty(options.CustomInfoText))
            {
                return CodeMenuEntryPixelInfo.Parse(options.CustomInfoText, color, screenPosition);
            }

            return $"RGB: {color.R}, {color.G}, {color.B}{Environment.NewLine}" +
                $"Hex: {ColorHelpers.ColorToHex(color)}{Environment.NewLine}" +
                $"X: {screenPosition.X} Y: {screenPosition.Y}";
        }

        return $"X: {screenPosition.X} Y: {screenPosition.Y}";
    }

    private SKColor SampleWorkspacePixel(int imageX, int imageY)
    {
        if (_gpuSnapshot != null && !_editorWorkspace.HasCpuWorkspaceImage)
        {
            try
            {
                Span<uint> one = stackalloc uint[1];
                _gpuSnapshot.ReadPixelPatch(imageX, imageY, 1, 1, one);
                uint bgra = one[0];
                return new SKColor((byte)(bgra >> 16), (byte)(bgra >> 8), (byte)bgra, (byte)(bgra >> 24));
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex, "GPU HUD pixel sample failed.");
                return SKColors.Black;
            }
        }

        return _editorWorkspace.GetWorkspacePixel(imageX, imageY);
    }

    private unsafe void UpdateMagnifier(Point imagePoint)
    {
        if (_request == null)
        {
            return;
        }

        EnsureMagnifierBitmap();
        if (_magnifierBitmap == null)
        {
            return;
        }

        int count = _magnifierBitmap.PixelSize.Width;
        int radius = count / 2;
        int centerX = (int)Math.Round(imagePoint.X);
        int centerY = (int)Math.Round(imagePoint.Y);

        using ILockedFramebuffer framebuffer = _magnifierBitmap.Lock();
        byte* destination = (byte*)framebuffer.Address;

        if (_gpuSnapshot != null && !_editorWorkspace.HasCpuWorkspaceImage)
        {
            int left = Math.Clamp(centerX - radius, 0, Math.Max(0, _imageWidth - 1));
            int top = Math.Clamp(centerY - radius, 0, Math.Max(0, _imageHeight - 1));
            int right = Math.Clamp(centerX + radius + 1, left + 1, _imageWidth);
            int bottom = Math.Clamp(centerY + radius + 1, top + 1, _imageHeight);
            int patchW = right - left;
            int patchH = bottom - top;
            int patchLen = checked(patchW * patchH);
            uint[] patch = ArrayPool<uint>.Shared.Rent(patchLen);
            try
            {
                _gpuSnapshot.ReadPixelPatch(left, top, patchW, patchH, patch.AsSpan(0, patchLen));
                for (int y = 0; y < count; y++)
                {
                    uint* dstRow = (uint*)(destination + (long)y * framebuffer.RowBytes);
                    int sy = Math.Clamp(centerY + y - radius, top, bottom - 1) - top;
                    int patchRow = sy * patchW;
                    for (int x = 0; x < count; x++)
                    {
                        int sx = Math.Clamp(centerX + x - radius, left, right - 1) - left;
                        dstRow[x] = patch[patchRow + sx];
                    }
                }
                return;
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex, "GPU magnifier patch readback failed.");
                for (int y = 0; y < count; y++)
                {
                    new Span<uint>(destination + (long)y * framebuffer.RowBytes, count).Fill(0xFF000000u);
                }
                return;
            }
            finally
            {
                ArrayPool<uint>.Shared.Return(patch);
            }
        }

        for (int y = 0; y < count; y++)
        {
            byte* row = destination + y * framebuffer.RowBytes;
            int sourceY = Math.Clamp(centerY + y - radius, 0, _imageHeight - 1);

            for (int x = 0; x < count; x++)
            {
                int sourceX = Math.Clamp(centerX + x - radius, 0, _imageWidth - 1);
                SKColor color = _editorWorkspace.GetWorkspacePixel(sourceX, sourceY);
                int offset = x * 4;
                row[offset] = color.Blue;
                row[offset + 1] = color.Green;
                row[offset + 2] = color.Red;
                row[offset + 3] = color.Alpha;
            }
        }
    }

    private void EnsureMagnifierBitmap()
    {
        if (_request == null)
        {
            return;
        }

        int count = NormalizeMagnifierPixelCount(_request.RegionCaptureOptions.MagnifierPixelCount);

        if (_magnifierBitmap?.PixelSize == new PixelSize(count, count))
        {
            return;
        }

        RecreateMagnifierBitmap(count);
    }

    private void RecreateMagnifierBitmap(int? requestedCount = null)
    {
        if (_request == null)
        {
            return;
        }

        int count = NormalizeMagnifierPixelCount(requestedCount ?? _request.RegionCaptureOptions.MagnifierPixelCount);
        _request.RegionCaptureOptions.MagnifierPixelCount = count;

        if (_magnifierBitmap?.PixelSize == new PixelSize(count, count))
        {
            _magnifierPixelGrid.PixelCount = count;
            return;
        }

        ClearMagnifierBitmap();
        _magnifierBitmap = new WriteableBitmap(
            new PixelSize(count, count),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);
        _magnifierImage.Source = _magnifierBitmap;
        _magnifierPixelGrid.PixelCount = count;
    }

    private void ClearMagnifierBitmap()
    {
        if (_magnifierImage != null && _magnifierImage.Source != null)
        {
            _magnifierImage.Source = null;
        }

        _magnifierBitmap?.Dispose();
        _magnifierBitmap = null;
    }

    private int NormalizeMagnifierPixelCount(int requestedCount)
    {
        double scale = double.IsFinite(RenderScaling) && RenderScaling > 0 ? RenderScaling : 1;
        int magnifierSize = Math.Clamp(_request?.RegionCaptureOptions.MagnifierSize ?? RegionCaptureOptions.MagnifierSizeMinimum,
            RegionCaptureOptions.MagnifierSizeMinimum,
            RegionCaptureOptions.MagnifierSizeMaximum);
        int sizeLimitedMaximum = (int)Math.Floor(
            magnifierSize * scale / RegionCaptureOptions.MagnifierPixelSizeMinimum);
        int maximum = Math.Clamp(
            sizeLimitedMaximum,
            RegionCaptureOptions.MagnifierPixelCountMinimum,
            RegionCaptureOptions.MagnifierPixelCountMaximum);

        if ((maximum & 1) == 0)
        {
            maximum--;
        }

        int count = Math.Clamp(requestedCount, RegionCaptureOptions.MagnifierPixelCountMinimum, maximum);
        if ((count & 1) == 0)
        {
            count = count < maximum ? count + 1 : count - 1;
        }

        return count;
    }

    private void UpdateSelectionInfo()
    {
        if (_request?.RegionCaptureOptions.ShowInfo != true)
        {
            _selectionInfoPanel.IsVisible = false;
            return;
        }

        // Show the size of the selection, or of the hovered window when nothing is selected yet.
        Rect selection = _regionOverlay.ActiveRectangle;
        if (!RegionSelectionOverlay.IsValid(selection))
        {
            _selectionInfoPanel.IsVisible = false;
            return;
        }

        int width = Math.Max(1, (int)Math.Round(selection.Width));
        int height = Math.Max(1, (int)Math.Round(selection.Height));
        // Same format as ShareX 21. X and Y are screen coordinates, matching the cursor info label.
        int screenX = _request.ScreenBounds.X + (int)Math.Round(selection.X);
        int screenY = _request.ScreenBounds.Y + (int)Math.Round(selection.Y);
        _selectionInfoText.Text = $"X: {screenX} Y: {screenY} W: {width} H: {height}";
        _selectionInfoPanel.IsVisible = true;

        double scale = Math.Max(1, RenderScaling);
        double baseWidth = _selectionInfoPanel.Bounds.Width > 0 ? _selectionInfoPanel.Bounds.Width : 100;
        double baseHeight = _selectionInfoPanel.Bounds.Height > 0 ? _selectionInfoPanel.Bounds.Height : 36;
        double left = selection.Left / scale;

        // Prefer below the selection, on the monitor containing its bottom-left corner.
        Point anchor = new Point(selection.Left, Math.Max(selection.Top, selection.Bottom - 1));
        Rect area = GetMonitorBounds(anchor);
        double panelScale = GetMonitorScaleFactor(anchor);
        double panelWidth = baseWidth * panelScale;
        double panelHeight = baseHeight * panelScale;
        double y = selection.Bottom / scale + 8 * panelScale;
        if (y + panelHeight > area.Bottom)
        {
            // Otherwise place it above the selection, on the monitor containing its top-left corner.
            anchor = new Point(selection.Left, selection.Top);
            area = GetMonitorBounds(anchor);
            panelScale = GetMonitorScaleFactor(anchor);
            panelWidth = baseWidth * panelScale;
            panelHeight = baseHeight * panelScale;
            y = selection.Top / scale - panelHeight;
        }

        double x = Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - panelWidth));
        y = Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - panelHeight));

        _selectionInfoScale.ScaleX = panelScale;
        _selectionInfoScale.ScaleY = panelScale;
        AvaloniaCanvas.SetLeft(_selectionInfoPanel, x);
        AvaloniaCanvas.SetTop(_selectionInfoPanel, y);
    }

    /// <summary>
    /// Returns the bounds, in window coordinates (DIPs), of the monitor containing the given image point.
    /// Falls back to the whole window when the point is not on any monitor.
    /// </summary>
    private Rect GetMonitorBounds(Point imagePoint)
    {
        Rect windowBounds = new Rect(Bounds.Size);
        if (_request == null)
        {
            return windowBounds;
        }

        PixelPoint desktopPoint = new PixelPoint(
            _request.ScreenBounds.X + (int)Math.Floor(imagePoint.X),
            _request.ScreenBounds.Y + (int)Math.Floor(imagePoint.Y));
        Screen? screen = Screens.ScreenFromPoint(desktopPoint);
        if (screen == null)
        {
            return windowBounds;
        }

        double scale = Math.Max(1, RenderScaling);
        Rect monitorBounds = new Rect(
            (screen.Bounds.X - _request.ScreenBounds.X) / scale,
            (screen.Bounds.Y - _request.ScreenBounds.Y) / scale,
            screen.Bounds.Width / scale,
            screen.Bounds.Height / scale).Intersect(windowBounds);
        return monitorBounds.Width > 0 && monitorBounds.Height > 0 ? monitorBounds : windowBounds;
    }

    /// <param name="panelScale">Scale applied to the panel by its render transform, see GetMonitorScaleFactor.</param>
    private void PositionPanelNearPointer(Control panel, Point pointer, double offset, Rect area, double panelScale = 1)
    {
        bool isMagnifierPanel = ReferenceEquals(panel, _magnifierPanel);
        double fallbackWidth = isMagnifierPanel ? _magnifierView.Width : 170;
        double fallbackHeight = isMagnifierPanel ? _magnifierView.Height + 53 : 205;
        double width = (panel.Bounds.Width > 0 ? panel.Bounds.Width : fallbackWidth) * panelScale;
        double height = (panel.Bounds.Height > 0 ? panel.Bounds.Height : fallbackHeight) * panelScale;
        offset *= panelScale;
        double x = pointer.X + offset;
        double y = pointer.Y + offset;

        if (x + width > area.Right)
        {
            x = pointer.X - width - offset;
        }

        if (y + height > area.Bottom)
        {
            y = pointer.Y - height - offset;
        }

        double targetX = Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - width));
        double targetY = Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - height));

        if (isMagnifierPanel)
        {
            double scale = Math.Max(1, RenderScaling);
            targetX = Math.Round(targetX * scale) / scale;
            targetY = Math.Round(targetY * scale) / scale;
            _magnifierTransform.X = targetX;
            _magnifierTransform.Y = targetY;
            _magnifierPixelGrid.InvalidateVisual();
        }
        else
        {
            AvaloniaCanvas.SetLeft(panel, targetX);
            AvaloniaCanvas.SetTop(panel, targetY);
        }
    }

    // button names the mouse button for the log, e.g. "right click".
    private void RunCaptureAction(RegionCaptureAction action, string button)
    {
        if (_request == null)
        {
            return;
        }

        string trigger = $"{button} ({action})";

        switch (action)
        {
            case RegionCaptureAction.None:
                break;
            case RegionCaptureAction.CancelCapture:
                CancelCapture(trigger);
                break;
            case RegionCaptureAction.RemoveShapeCancelCapture:
                if (!TryRemoveRegionAt(_lastPointerPoint))
                {
                    CancelCapture($"{trigger} with no region under the pointer");
                }
                break;
            case RegionCaptureAction.RemoveShape:
                TryRemoveRegionAt(_lastPointerPoint);
                break;
            case RegionCaptureAction.SwapToolType:
                if (_regionToolActive)
                {
                    ActivateAnnotationTool();
                }
                else
                {
                    ActivateRegionTool();
                }
                break;
            case RegionCaptureAction.CaptureFullscreen:
                Complete(new Rect(0, 0, _imageWidth, _imageHeight), trigger, includeWindowInfo: false);
                break;
            case RegionCaptureAction.CaptureActiveMonitor:
                CompleteActiveMonitor(trigger);
                break;
            case RegionCaptureAction.CaptureLastRegion:
                CompleteLastRegion(trigger);
                break;
            case RegionCaptureAction.CaptureSelection:
                TryCompleteSelection(trigger);
                break;
        }
    }

    /// <summary>
    /// Captures the current selection and any added regions, or the hovered window or control when nothing is
    /// selected yet. Returns false when there is nothing to capture.
    /// </summary>
    private bool TryCompleteSelection(string trigger)
    {
        if (!HasAnyRegion() && _regionToolActive && RegionSelectionOverlay.IsValid(_regionOverlay.HoverRectangle))
        {
            SetSelection(new CaptureRegion(_regionOverlay.HoverShape, _regionOverlay.HoverRectangle), _hoverCandidate);
        }

        if (!HasAnyRegion())
        {
            return false;
        }

        CompleteSelection(trigger);
        return true;
    }

    private void CompleteLastRegion(string trigger)
    {
        if (_request == null)
        {
            return;
        }

        IReadOnlyList<DrawingRectangle> lastRegions = RegionCaptureIntegration.LastRegionRectangles.Count > 0
            ? RegionCaptureIntegration.LastRegionRectangles
            : [RegionCaptureIntegration.LastRegionRectangle];
        List<Rect> regions = [];

        foreach (DrawingRectangle lastRegion in lastRegions)
        {
            if (lastRegion.Width <= 0 || lastRegion.Height <= 0)
            {
                continue;
            }

            DrawingRectangle screenRectangle = DrawingRectangle.Intersect(lastRegion, _request.ScreenBounds);
            if (screenRectangle.Width > 0 && screenRectangle.Height > 0)
            {
                regions.Add(new Rect(
                    screenRectangle.X - _request.ScreenBounds.X,
                    screenRectangle.Y - _request.ScreenBounds.Y,
                    screenRectangle.Width,
                    screenRectangle.Height));
            }
        }

        if (regions.Count == 0)
        {
            return;
        }

        Complete(regions, trigger, includeWindowInfo: false);
    }

    private void CompleteActiveMonitor(string trigger)
    {
        if (_request == null)
        {
            return;
        }

        PixelPoint desktopPoint = new PixelPoint(
            _request.ScreenBounds.X + (int)Math.Round(_lastPointerPoint.X),
            _request.ScreenBounds.Y + (int)Math.Round(_lastPointerPoint.Y));
        Screen? screen = Screens.ScreenFromPoint(desktopPoint);
        if (screen == null)
        {
            return;
        }

        Rect relative = new Rect(
            screen.Bounds.X - _request.ScreenBounds.X,
            screen.Bounds.Y - _request.ScreenBounds.Y,
            screen.Bounds.Width,
            screen.Bounds.Height);
        Complete(RegionSelectionOverlay.Intersect(relative,
            new Rect(0, 0, _imageWidth, _imageHeight)),
            trigger,
            includeWindowInfo: false);
    }

    private void CompleteSelection(string trigger)
    {
        Complete(GetSelectedRegions(), trigger);
    }

    internal void CompleteRegionForSimHarness(Rect selection, string trigger)
    {
        if (!SimHarnessGuard.IsActive || _closing || _disposed || _request == null)
        {
            return;
        }

        Complete(selection, trigger, includeWindowInfo: false);
    }

    private void Complete(Rect selection, string trigger, bool includeWindowInfo = true)
    {
        Complete([CaptureRegion.FromRectangle(selection)], trigger, includeWindowInfo);
    }

    private void Complete(IReadOnlyList<Rect> selections, string trigger, bool includeWindowInfo)
    {
        Complete(selections.Select(CaptureRegion.FromRectangle).ToList(), trigger, includeWindowInfo);
    }

    /// <summary>
    /// Captures the bounds of <paramref name="selections"/>. With more than one region, or an ellipse or freehand
    /// region, pixels outside every region are transparent, matching the classic region capture.
    /// <paramref name="trigger"/> says what ended the capture, for the log.
    /// </summary>
    private void Complete(IReadOnlyList<CaptureRegion> selections, string trigger, bool includeWindowInfo = true)
    {
        if (!IsGeometryInputAllowed || _request == null)
        {
            return;
        }

        List<DrawingRectangle> regions = [];
        List<CaptureRegion> shapes = [];

        foreach (CaptureRegion region in selections)
        {
            Rect selection = region.Bounds;
            if (!RegionSelectionOverlay.IsValid(selection))
            {
                continue;
            }

            int left = Math.Clamp((int)Math.Floor(selection.Left), 0, _imageWidth - 1);
            int top = Math.Clamp((int)Math.Floor(selection.Top), 0, _imageHeight - 1);
            int right = Math.Clamp((int)Math.Ceiling(selection.Right), left + 1, _imageWidth);
            int bottom = Math.Clamp((int)Math.Ceiling(selection.Bottom), top + 1, _imageHeight);
            regions.Add(new DrawingRectangle(left, top, right - left, bottom - top));
            shapes.Add(region);
        }

        if (regions.Count == 0)
        {
            return;
        }

        DrawingRectangle bounds = regions.Aggregate(DrawingRectangle.Union);
        SKBitmap? output;

        if (_gpuSnapshot != null && !_editorWorkspace.HasCpuWorkspaceImage && !_editorWorkspace.HasWorkspaceAnnotations)
        {
            // Read only the selected union rectangle from the snapshot's independent immutable readback texture.
            try
            {
                output = _gpuSnapshot.ReadbackSubrect(bounds);
            }
            catch (Exception ex)
            {
                DebugHelper.WriteException(ex, "DXGI GPU snapshot readback failed.");
                output = null;
            }
        }
        else
        {
            if (!_cursorPromotedToAnnotation && _pendingCursorBitmap != null && _editorWorkspace.HasWorkspaceAnnotations)
            {
                PromotePendingCursorToAnnotation();
            }

            output = _editorWorkspace.GetSnapshot(new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height));
        }

        if (output == null)
        {
            CancelCapture("the selected area could not be read");
            return;
        }

        // Composite any unpromoted deferred cursor BEFORE shape/multi-region masking so cursor pixels never leak outside a mask.
        if (!_cursorPromotedToAnnotation && _pendingCursorBitmap != null)
        {
            DrawingRectangle cursorRect = new(
                _pendingCursorPosition.X,
                _pendingCursorPosition.Y,
                _pendingCursorBitmap.Width,
                _pendingCursorBitmap.Height);
            if (cursorRect.IntersectsWith(bounds))
            {
                using SKCanvas canvas = new(output);
                canvas.DrawBitmap(_pendingCursorBitmap, cursorRect.X - bounds.X, cursorRect.Y - bounds.Y);
            }
        }

        if (shapes.Any(shape => !shape.IsRectangle))
        {
            List<SKPath> paths = shapes.Select(shape => shape.CreatePath(-bounds.X, -bounds.Y)).ToList();
            try
            {
                SKBitmap masked = RegionCaptureTasks.ApplyRegionMask(output, paths);
                output.Dispose();
                output = masked;
            }
            finally
            {
                paths.ForEach(path => path.Dispose());
            }
        }
        else if (regions.Count > 1)
        {
            List<DrawingRectangle> localRegions = regions
                .Select(region => new DrawingRectangle(region.X - bounds.X, region.Y - bounds.Y, region.Width, region.Height))
                .ToList();
            SKBitmap masked = RegionCaptureTasks.ApplyRegionMask(output, localRegions);
            output.Dispose();
            output = masked;
        }

        DrawingRectangle screenRectangle = ToScreenRectangle(bounds);
        WindowInfo? windowInfo = includeWindowInfo ? FindTopLevelWindowInfo(screenRectangle) : null;
        IntPtr windowHandle = includeWindowInfo && shapes.Count == 1 && shapes[0].IsRectangle &&
            _selectedCandidate is { IsWindow: true } && _selectedCandidate.Rectangle == screenRectangle
            ? _selectedCandidate.Handle
            : IntPtr.Zero;

        bool isOpaqueResult = _request?.ScreenshotIsOpaque == true &&
            _viewModel?.IsDirty != true &&
            !_editorWorkspace.HasWorkspaceAnnotations &&
            shapes.Count == 1 &&
            shapes[0].IsRectangle &&
            regions.Count <= 1;

        _pendingResult = new AvaloniaRegionCaptureResult(
            output,
            screenRectangle,
            windowInfo,
            _viewModel?.IsDirty == true,
            windowHandle)
        {
            IsKnownOpaque = isOpaqueResult
        };
        RegionCaptureIntegration.SetLastRegion(screenRectangle, regions.Select(ToScreenRectangle).ToArray());
        EndReason = regions.Count > 1 ? $"{trigger}, {regions.Count} regions" : trigger;
        _closing = true;
        RegionCaptureIntegration.NotifyWindowClosing(this, triggeredByEscape: false);
        ReleaseCursorClip();

        if (windowHandle != IntPtr.Zero)
        {
            // The window may be captured again from the screen right after this one closes, so it must not fade out.
            DisableWindowTransitions();
        }

        FinishOrParkSession();
    }

    private void DisableWindowTransitions()
    {
        IntPtr handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;

        if (OperatingSystem.IsWindows() && handle != IntPtr.Zero)
        {
            int disabled = 1;
            NativeMethods.DwmSetWindowAttribute(handle, (int)DWMWINDOWATTRIBUTE.DWMWA_TRANSITIONS_FORCEDISABLED,
                ref disabled, sizeof(int));
        }
    }

    private DrawingRectangle ToScreenRectangle(DrawingRectangle imageRectangle)
    {
        return new DrawingRectangle(
            _request!.ScreenBounds.X + imageRectangle.X,
            _request.ScreenBounds.Y + imageRectangle.Y,
            imageRectangle.Width,
            imageRectangle.Height);
    }

    private WindowInfo? FindTopLevelWindowInfo(DrawingRectangle selectedRectangle)
    {
        if (_selectedCandidate is { IsWindow: true })
        {
            return _selectedCandidate.GetWindowInfo();
        }

        // Prefer the window under the cursor (the clicked window), because the selection center can be covered by another window.
        DrawingPoint point = new DrawingPoint(
            _request!.ScreenBounds.X + (int)_lastPointerPoint.X,
            _request.ScreenBounds.Y + (int)_lastPointerPoint.Y);

        if (!selectedRectangle.Contains(point))
        {
            point = new DrawingPoint(
                selectedRectangle.Left + selectedRectangle.Width / 2,
                selectedRectangle.Top + selectedRectangle.Height / 2);
        }

        return _windows.FirstOrDefault(window => window.IsWindow && window.Rectangle.Contains(point))?.GetWindowInfo();
    }

    private void CancelCapture(string reason) => CancelCaptureCore(reason, triggeredByEscape: false);

    private void CancelCaptureFromEscape() => CancelCaptureCore("Esc pressed", triggeredByEscape: true);

    private void CancelCaptureCore(string reason, bool triggeredByEscape)
    {
        if (_closing)
        {
            return;
        }

        EndReason = reason;
        _closing = true;
        RegionCaptureIntegration.NotifyWindowClosing(this, triggeredByEscape);
        _pendingResult = null;
        ReleaseCursorClip();
        FinishOrParkSession();
    }

    private void FinishOrParkSession()
    {
        if (!AllowReuse || _disposed || !HasOpenedOnce || _geometryRejected || _startupException != null)
        {
            BeginRetireAndClose();
            return;
        }

        ParkWindowForReuse();
    }

    private void ParkWindowForReuse()
    {
        if (_disposed) return;

        AvaloniaRegionCaptureResult? result = _pendingResult;
        _pendingResult = null;
        Exception? parkError = null;
        _keyboardInputEnabled = false;
        _keysHeldAtOpen.Clear();
        _suppressNextEscapeKeyUp = false;
        _pendingEscapeCancel = false;
        Interlocked.Increment(ref _sessionGeneration);

        try
        {
            // Hide first (0 ms with DWMWA_TRANSITIONS_FORCEDISABLED) so screen is clear immediately.
            try
            {
                Hide();
            }
            finally
            {
                IsInternalMaintenanceShow = false;
            }

            // Uncloak only once hidden, so a rehearsed window is never drawn; the next Show() then appears normally.
            // If Windows refuses, the window stays marked cloaked and the throw below retires it instead of parking it.
            if (_cloakedForRehearsal)
            {
                if (!SimHarnessGuard.IsActive)
                {
                    IntPtr rehearsedHandle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                    if (!TrySetCloaked(rehearsedHandle, false, out _))
                    {
                        throw new InvalidOperationException("The rehearsed region capture window could not be uncloaked.");
                    }

                    _cloakedForRehearsal = false;
                    if (!RemoveRehearsalInputGuards(rehearsedHandle))
                    {
                        throw new InvalidOperationException("The rehearsed region capture window could not be made activatable again.");
                    }
                }
                else
                {
                    _cloakedForRehearsal = false;
                }
            }
            ReleaseCursorClip();
            RegionCaptureIntegration.UnregisterWindow(this);
            _request?.Diagnostics?.PublishOnce();

            // The window list is rebuilt on the next open; a parked window need not keep a stale copy alive.
            _windows = Array.Empty<SimpleWindowInfo>();
            _hoverCandidate = null;
            _selectedCandidate = null;

            ClearDeferredCursorVisual(disposeBitmap: false);
            if (!_cursorPromotedToAnnotation)
            {
                _pendingCursorBitmap?.Dispose();
            }
            _pendingCursorBitmap = null;

            DxgiAngleSurfaceSource? gpuSource = Interlocked.Exchange(ref _gpuSurfaceSource, null);
            gpuSource?.BeginRetirement();

            // Drain any earlier un-executed deferred cleanup before stashing this session's teardown.
            CompleteDeferredParkCleanup();

            Volatile.Write(ref _deferredParkNeedsWorkspaceReset, _workspacePrepared ? 1 : 0);
            _workspacePrepared = false;
            _deferredParkScreenshot = !_workspaceOwnsScreenshot ? _request?.Screenshot : null;
            _workspaceOwnsScreenshot = false;
            _deferredParkReplacements = Interlocked.Exchange(ref _initialGpuReplacementResources, null);
            _deferredParkGpuSource = gpuSource;
            _deferredParkGpuSnapshot = Interlocked.Exchange(ref _gpuSnapshot, null);
            _request = null;
            IsParkedForReuse = true;
            if (result == null)
            {
                // Cancelled capture: no WorkerTask or clipboard Commit follows, so tear down immediately in-place.
                CompleteDeferredParkCleanup();
            }
        }
        catch (Exception ex)
        {
            parkError = ex;
            AllowReuse = false;
            IsParkedForReuse = false;
            CompleteDeferredParkCleanup();
        }

        if (parkError != null)
        {
            result?.Image.Dispose();
            _completionSource.TrySetException(parkError);
        }
        else
        {
            // Complete the capture Task immediately so WorkerTask PNG encode + disk write begins with zero UI-teardown delay.
            // When a capture result is handed off, defer ANGLE/EGL surface teardown until WorkerTask signals post-capture
            // completion (with a 25 ms fallback for direct callers) so UI-thread clipboard Commit never stalls behind EGL teardown.
            int ticket = Interlocked.Increment(ref _deferredParkTicket);
            if (result != null)
            {
                ScheduleFallbackDeferredParkCleanup(ticket);
            }

            if (!_completionSource.TrySetResult(result))
            {
                result?.Image.Dispose();
                CompleteDeferredParkCleanup();
            }
        }
    }

    private async void ScheduleFallbackDeferredParkCleanup(int ticket)
    {
        try
        {
            await Task.Delay(25).ConfigureAwait(false);
            if (Volatile.Read(ref _deferredParkTicket) != ticket || _disposed)
            {
                return;
            }

            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (Volatile.Read(ref _deferredParkTicket) == ticket && !_disposed && IsParkedForReuse)
                {
                    CompleteDeferredParkCleanup();
                }
            }, Avalonia.Threading.DispatcherPriority.Background);
        }
        catch
        {
        }
    }

    /// <summary>
    /// Shrinks the parked hidden window's ANGLE/D3D11 swapchain from full desktop size (~80-120 MB commit)
    /// down to 1x1 off-screen during idle while keeping the XAML tree, EditorView, toolbar, and DPI-locked HWND warm.
    /// </summary>
    internal async Task TrimSwapchainForIdleAsync()
    {
        CompleteDeferredParkCleanup();
        if (_disposed || !HasOpenedOnce || IsVisible || _request != null || !IsParkedForReuse || WasTrimmedForIdle)
        {
            return;
        }

        ClearDeferredCursorVisual(disposeBitmap: true);
        ClearMagnifierBitmap();

        long trimGeneration = Volatile.Read(ref _sessionGeneration);
        try
        {
            Topmost = false;
            ShowActivated = false;
            Width = 1;
            Height = 1;
            Helpers.EnsureWindowPosition(this, -32000, -32000);
            WasTrimmedForIdle = true;
            IsInternalMaintenanceShow = true;
            Show();

            Compositor? compositor = ElementComposition.GetElementVisual(this)?.Compositor;
            if (compositor != null)
            {
                InvalidateVisual();
                await Task.WhenAny(compositor.RequestCompositionBatchCommitAsync().Rendered, Task.Delay(500));
                if (!_disposed && _request == null && Volatile.Read(ref _sessionGeneration) == trimGeneration)
                {
                    InvalidateVisual();
                    await Task.WhenAny(compositor.RequestCompositionBatchCommitAsync().Rendered, Task.Delay(500));
                }
            }
        }
        catch
        {
        }
        finally
        {
            try
            {
                if (!_disposed && _request == null && Volatile.Read(ref _sessionGeneration) == trimGeneration)
                {
                    Hide();
                }
            }
            finally
            {
                IsInternalMaintenanceShow = false;
            }
        }
    }

    private void BeginRetireAndClose()
    {
        if (_disposed) return;
        CompleteDeferredParkCleanup();

        // Mark retiring BEFORE checking HasActiveGpuBindings so a concurrent Frame-1 Render() cannot
        // begin binding ANGLE textures after we commit to the synchronous Close() path.
        DxgiAngleSurfaceSource? gpuSource = _gpuSurfaceSource;
        gpuSource?.BeginRetirement();

        if (gpuSource is not { HasActiveGpuBindings: true })
        {
            _allowNativeClose = true;
            Close();
            return;
        }

        if (_retireAndCloseStarted) return;
        _retireAndCloseStarted = true;
        _ = RetireGpuSurfaceAndCloseAsync();
    }

    private async Task RetireGpuSurfaceAndCloseAsync()
    {
        try
        {
            await _editorWorkspace.RetireDirectSurfaceAsync();
        }
        catch (Exception ex)
        {
            DebugHelper.WriteException(ex, "GPU surface render-thread retirement failed.");
        }
        finally
        {
            DxgiAngleSurfaceSource.DisposePreviewResources(Interlocked.Exchange(ref _initialGpuReplacementResources, null));

            DxgiAngleSurfaceSource? gpuSource = Interlocked.Exchange(ref _gpuSurfaceSource, null);
            if (gpuSource != null)
            {
                gpuSource.Dispose();
                if (gpuSource.HasEverBoundPreviewTiles)
                {
                    _requiresReplacementGpuPreviewForRetry = true;
                }
            }
            if (!_preserveRequestResourcesForRetry)
            {
                Interlocked.Exchange(ref _gpuSnapshot, null)?.Dispose();
            }
            else
            {
                Interlocked.Exchange(ref _gpuSnapshot, null);
            }

            if (!_disposed)
            {
                _allowNativeClose = true;
                Close();
            }
        }
    }

    private bool HasValidSelection()
    {
        if (_request == null)
        {
            return false;
        }

        CaptureRegion selection = _regionOverlay.Selection;
        return selection.Bounds.Width >= RegionCaptureOptions.MinimumSize &&
            selection.Bounds.Height >= RegionCaptureOptions.MinimumSize &&
            (selection.Shape != RegionShape.Freehand || selection.Points is { Count: >= 3 });
    }

    // A freehand region can be moved but has no resize nodes.
    private bool CanResizeSelection() => HasValidSelection() && _regionOverlay.Selection.Shape != RegionShape.Freehand;

    private bool IsMultiRegionMode => _request is { AllowMultipleRegions: true, RegionCaptureOptions.MultiRegionMode: true };

    private bool IsQuickCapture => _request?.RegionCaptureOptions.QuickCapture == true && !IsMultiRegionMode;

    private bool HasAnyRegion() => HasValidSelection() || _regions.Count > 0;

    private List<CaptureRegion> GetSelectedRegions()
    {
        List<CaptureRegion> regions = [.. _regions];
        if (HasValidSelection())
        {
            regions.Add(_regionOverlay.Selection);
        }

        return regions;
    }

    /// <summary>Returns the index of the topmost added region containing the point, or -1.</summary>
    private int FindRegionAt(Point point)
    {
        for (int i = _regions.Count - 1; i >= 0; i--)
        {
            if (_regions[i].Contains(point))
            {
                return i;
            }
        }

        return -1;
    }

    private bool IsPointInAnyRegion(Point point)
    {
        return (HasValidSelection() && _regionOverlay.Selection.Contains(point)) || FindRegionAt(point) >= 0;
    }

    /// <summary>In multi region mode, keeps the current selection as an added region before another one starts.</summary>
    private void AddSelectionToRegions()
    {
        if (IsMultiRegionMode && HasValidSelection())
        {
            _regions.Add(_regionOverlay.Selection);
            _regionOverlay.Regions = [.. _regions];
        }
    }

    private void RemoveRegion(int index)
    {
        if (index < 0 || index >= _regions.Count)
        {
            return;
        }

        _regions.RemoveAt(index);
        _regionOverlay.Regions = [.. _regions];
        UpdateHover(_lastPointerPoint);
    }

    private bool TryRemoveRegionAt(Point point)
    {
        if (HasValidSelection() && _regionOverlay.Selection.Contains(point))
        {
            ClearSelection();
            return true;
        }

        int index = FindRegionAt(point);
        if (index >= 0)
        {
            RemoveRegion(index);
            return true;
        }

        return false;
    }

    private Point ClampPoint(Point point)
    {
        Size size = GetImageSize();
        return new Point(
            Math.Clamp(point.X, 0, size.Width),
            Math.Clamp(point.Y, 0, size.Height));
    }

    private Size GetImageSize()
    {
        return _request == null
            ? default
            : new Size(_imageWidth, _imageHeight);
    }

    private void ConfigureInitialPixelBounds()
    {
        if (_request == null)
        {
            return;
        }

        _request.Diagnostics?.RecordConfigureBoundsStart();

        // Set Position exactly once, while the HWND still has its small initial size, on the monitor Windows will take the
        // overlay's DPI from once it spans the desktop, so Avalonia and Windows agree on its scale. Then move it into place
        // in screen pixels without reassigning Position, which would let Avalonia change its cached scale.
        DpiAnchorInfo anchor = RegionCaptureFixedScale.ResolveAnchor(_request.ScreenBounds);
        _expectedAnchorDpi = anchor.ExpectedDpi;
        _hasExpectedAnchorDpi = anchor.HasExpectedDpi;
        Position = new PixelPoint(anchor.AnchorPoint.X, anchor.AnchorPoint.Y);
        _request.Diagnostics?.RecordDpiAnchorSet();

        // From here the overlay spans monitors and is sized in device pixels. Keep the scale it now has, or Windows switches
        // it between the monitors' DPIs while it is resized and moved (mixed scaling) and selections miss the screenshot.
        IntPtr handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        _anchoredHandle = handle;
        RegionCaptureFixedScale.Apply(handle);
        DisableWindowTransitions();
        _request.Diagnostics?.RecordFixedScaleApplied(handle);

        if (SimHarnessGuard.IsActive)
        {
            if (handle == IntPtr.Zero || !SimHarnessGuard.ApplyCloakedWindowGuards(this))
            {
                AllowReuse = false;
                throw new InvalidOperationException("SimHarnessGuard failed to cloak RegionCaptureWindow before show.");
            }
        }

        // A rehearsal opens at the real bounds, so it may only go ahead once Windows confirms the window is cloaked.
        if (!SimHarnessGuard.IsActive && _request.Prewarm && _request.Rehearsal)
        {
            _cloakedForRehearsal = TrySetCloaked(handle, true, out bool cloakSet);
            if (!_cloakedForRehearsal && cloakSet)
            {
                // Windows took the cloak without confirming it: undo it, and never keep a window that might stay invisible.
                TrySetCloaked(handle, false, out bool uncloakSet);
                if (!uncloakSet)
                {
                    AllowReuse = false;
                }
            }

            if (_cloakedForRehearsal && !AddRehearsalInputGuards(handle))
            {
                // Without WS_EX_NOACTIVATE the cloaked window could be activated: run the small prewarm instead.
                _cloakedForRehearsal = false;
                bool guardsRemoved = RemoveRehearsalInputGuards(handle);
                TrySetCloaked(handle, false, out bool uncloakSet);
                if (!uncloakSet || !guardsRemoved)
                {
                    AllowReuse = false;
                }
            }
        }

        if (_request.Prewarm && !_cloakedForRehearsal)
        {
            Topmost = false;
            ShowActivated = false;
            double scaling = GetRenderScaling();
            Width = 64 / scaling;
            Height = 64 / scaling;
            Helpers.EnsureWindowPosition(this, _request.ScreenBounds.X, -32000);
            WasTrimmedForIdle = true;
        }
        else if (_cloakedForRehearsal)
        {
            // Not topmost and never activated: the cloaked window must not change z-order or focus for anyone.
            Topmost = false;
            ShowActivated = false;
            ApplyPixelSize();
            Helpers.EnsureWindowPosition(this, _request.ScreenBounds.X, _request.ScreenBounds.Y);
            _appliedScreenBounds = _request.ScreenBounds;
        }
        else
        {
            ApplyPixelSize();
            Helpers.EnsureWindowPosition(this, _request.ScreenBounds.X, _request.ScreenBounds.Y);
            _appliedScreenBounds = _request.ScreenBounds;
        }
        _request.Diagnostics?.RecordConfigureBoundsEnd();
    }

    private void ApplyPixelSize()
    {
        if (_request == null)
        {
            return;
        }

        double scaling = double.IsFinite(RenderScaling) && RenderScaling > 0 ? RenderScaling : 1;
        Width = _request.ScreenBounds.Width / scaling;
        Height = _request.ScreenBounds.Height / scaling;
    }

    private double GetRenderScaling() => double.IsFinite(RenderScaling) && RenderScaling > 0 ? RenderScaling : 1;

    private void UpdatePixelTransforms()
    {
        double scaling = GetRenderScaling();
        _appliedPixelScaling = scaling;
        _regionTransform.LayoutTransform = new ScaleTransform(1 / scaling, 1 / scaling);
        if (_viewModel != null)
        {
            _viewModel.DpiScale = scaling;
            _viewModel.Zoom = 1;
        }
        // UpdateHud switches the cursors to the scaling of the monitor under the pointer.
        _cursorScaling = scaling;
        _regionInputSurface.Cursor = CursorAssetLoader.GetCrosshairCursor(scaling);
        foreach (Border node in _regionResizeNodes.Values)
        {
            node.Cursor = CursorAssetLoader.GetOpenHandCursor(scaling);
        }
    }

    private double GetInitialScaling()
    {
        if (_request == null)
        {
            return 1;
        }

        System.Drawing.Point anchor = RegionCaptureFixedScale.GetDpiAnchor(_request.ScreenBounds);
        return Screens.ScreenFromPoint(new PixelPoint(anchor.X, anchor.Y))?.Scaling ?? Screens.Primary?.Scaling ?? 1;
    }

    private static byte GetDimAlpha(RegionCaptureOptions options)
    {
        if (options.BackgroundDimStrength <= 0)
        {
            return 0;
        }

        return (byte)Math.Clamp((int)Math.Round(options.BackgroundDimStrength / 100d * 255), 0, 255);
    }

    private static double Distance(Point first, Point second)
    {
        double dx = second.X - first.X;
        double dy = second.Y - first.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private enum RegionInteraction
    {
        None,
        PendingHover,
        Creating,
        Moving,
        Resizing
    }
}
