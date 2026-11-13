using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.EventSystems;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using Vocalith.Logging;
using UnityEventSystem = UnityEngine.EventSystems.EventSystem;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem.UI;
#endif

namespace Vocalith.UI
{
    public enum UILayer { Screen, Modal, Overlay, Toast }

    /// <summary>
    /// 单队列、可审计的 UI 导航事务执行器。公共导航入口只负责构造请求；
    /// 所有实例化、生命周期、栈修改与释放均由同一个执行器串行处理。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class UIManager : MonoBehaviour
    {
        private enum NavigationKind
        {
            ReplaceRoot,
            PushScreen,
            ReplaceTopScreen,
            ShowModal,
            Close,
            Reset,
            EnsureOverlay,
        }

        private sealed class NavigationRequest
        {
            public NavigationKind Kind;
            public UINavigationOperation Operation;
            public Type ScreenType;
            public Action<UIScreen> Configure;
            public UINavigationOptions Options;
            public UIScreen Target;
            public long CapturedSnapshotVersion;
            public UIScreen CapturedTop;
            public UIResetScope ResetScope;
            public UIOverlayLifetime OverlayLifetime;
            public string RouteId;
            public UIExitPolicy ExitPolicy;
            public bool RequiresVisibleExitControl;
            public long Generation;
            public bool CancelRequested;
            public UIScreen PreparedScreen;
        }

        private sealed class OverlayEntry
        {
            public OverlayEntry(UIScreen screen, UIOverlayLifetime lifetime)
            {
                Screen = screen;
                Lifetime = lifetime;
            }

            public UIScreen Screen { get; }
            public UIOverlayLifetime Lifetime { get; }
        }

        private sealed class AddressablesUIScreenInstanceProvider : IUIScreenInstanceProvider
        {
            public IUIScreenInstanceRequest BeginInstantiate(Type screenType, Transform parent)
            {
                string address = GetPrefabAddress(screenType);
                return new AddressablesUIScreenInstanceRequest(Addressables.InstantiateAsync(address, parent));
            }

            public void Release(GameObject instance)
            {
                if (instance != null)
                {
                    Addressables.ReleaseInstance(instance);
                }
            }
        }

        private sealed class AddressablesUIScreenInstanceRequest : IUIScreenInstanceRequest
        {
            private readonly AsyncOperationHandle<GameObject> handle;
            private bool completionCaptured;
            private bool failedHandleReleased;
            private bool succeeded;
            private GameObject instance;
            private Exception exception;

            public AddressablesUIScreenInstanceRequest(AsyncOperationHandle<GameObject> handle)
            {
                this.handle = handle;
            }

            public bool IsDone => handle.IsDone;

            public bool Succeeded
            {
                get
                {
                    CaptureCompletion();
                    return succeeded;
                }
            }

            public GameObject Instance
            {
                get
                {
                    CaptureCompletion();
                    return instance;
                }
            }

            public Exception Exception
            {
                get
                {
                    CaptureCompletion();
                    return exception;
                }
            }

            public void ReleaseFailedHandleOnce()
            {
                CaptureCompletion();
                if (failedHandleReleased || !completionCaptured || succeeded || !handle.IsValid())
                {
                    return;
                }

                failedHandleReleased = true;
                Addressables.Release(handle);
            }

            private void CaptureCompletion()
            {
                if (completionCaptured || !handle.IsDone)
                {
                    return;
                }

                completionCaptured = true;
                exception = handle.OperationException;
                succeeded = handle.Status == AsyncOperationStatus.Succeeded && handle.Result != null;
                instance = succeeded ? handle.Result : null;
            }
        }

        public static UIManager Instance { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticState()
        {
            Instance = null;
        }

        [Header("Roots")]
        public Canvas rootCanvas;
        public RectTransform layerScreen;
        public RectTransform layerModal;
        public RectTransform layerOverlay;
        public RectTransform layerToast;

        [Header("Navigation Authored References")]
        [SerializeField] private RectTransform stagingLayer;
        [SerializeField] private CanvasGroup stagingCanvasGroup;
        [SerializeField] private CanvasGroup navigationInputShield;
        [SerializeField] private UIInkWipeGraphic transitionCurtain;
        [SerializeField] private UIPageCapture pageCapture;
        public UIPageCapture PageCapture => pageCapture;

        [Header("Defaults")]
        public float defaultShow = 0.15f;
        public float defaultHide = 0.12f;

        [Header("Scaling")]
        [SerializeField, Min(0.1f)] private float minUIScale = 0.5f;
        [SerializeField, Min(0.1f)] private float maxUIScale = 2f;
        [SerializeField, Min(0.1f)] private float defaultUIScale = FallbackUIScale;
        [SerializeField, Min(0f)] private float minimumScreenFontSize = 18f;

        private const float FallbackUIScale = 1f;

        private CanvasScaler rootCanvasScaler;
        private readonly UITextReadability textReadability = new();
        private Vector2 rootCanvasBaseReferenceResolution = new(1920f, 1080f);
        private readonly UIScreenViewportLayout screenViewport = new();
        private float rootCanvasBaseScaleFactor = 1f;
        private bool hasRootCanvasBaseReferenceResolution;
        private float currentUIScale = FallbackUIScale;
        private readonly List<ResponsiveLayoutGroupFitter> responsiveLayoutFitters = new();
        private UIButtonPressScaleAutoInstaller buttonPressScaleInstaller;

        // 保留 List 便于事务在 commit 点做精确修改；外部只能获取 Snapshot 的只读副本。
        private readonly List<UIScreen> screenStack = new();
        private readonly List<UIScreen> modalStack = new();
        private readonly List<UIScreen> overlayStack = new();
        private readonly Dictionary<Type, OverlayEntry> overlaysByType = new();
        private readonly List<NavigationRequest> pendingRequests = new();
        private readonly HashSet<int> providerOwnedInstanceIds = new();
        private readonly HashSet<int> releasedInstanceIds = new();
        private readonly HashSet<UIScreen> closingScreens = new();

        // 测试通过 friend assembly 注入 fake provider；生产默认走 Addressables。
        private IUIScreenInstanceProvider instanceProvider;
        private NavigationRequest activeRequest;
        private bool queueRunning;
        private long snapshotVersion;
        private long navigationGeneration;
        private bool exclusiveBarrier;
        private UIScreen exclusiveRoot;

        public UINavigationSnapshot Snapshot => new(snapshotVersion, screenStack, modalStack, overlayStack);

        /// <summary>
        /// 当导航队列正在加载、提交、淡入淡出或等待下一项时返回 true。
        /// UI InputAction 不经过 GraphicRaycaster，因此输入路由需要用这个状态阻断过渡期快捷键。
        /// </summary>
        public bool IsNavigationBusy => queueRunning || activeRequest != null || pendingRequests.Count > 0;

        public float CurrentUIScale => currentUIScale;

        public float MinUIScale
        {
            get
            {
                ResolveUIScaleRange(out float min, out _);
                return min;
            }
        }

        public float MaxUIScale
        {
            get
            {
                ResolveUIScaleRange(out _, out float max);
                return max;
            }
        }

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }

            Instance = this;
            DontDestroyOnLoad(gameObject);
            instanceProvider ??= new AddressablesUIScreenInstanceProvider();
            EnsureEventSystem();
            currentUIScale = ClampUIScale(defaultUIScale);
            CacheRootCanvasScaler();
            EnsureLayerRoots();
            ConfigureAuthoredNavigationReferences();
            EnsureButtonPressScaleInstaller();
            ApplyRootCanvasScale();
            ApplyResponsiveLayouts();
            ResetGameCameraViewports();
            SceneManager.sceneLoaded += HandleSceneLoaded;
        }

        private void OnEnable() => Canvas.preWillRenderCanvases += ApplyTextReadability;

        private void OnDisable()
        {
            Canvas.preWillRenderCanvases -= ApplyTextReadability;
            textReadability.Restore();
        }

        private void ApplyTextReadability()
        {
            screenViewport.ApplyOverrideCanvasClipping(rootCanvas);
            textReadability.Apply(rootCanvas, minimumScreenFontSize);
        }

        private void OnDestroy()
        {
            if (Instance == this)
            {
                SceneManager.sceneLoaded -= HandleSceneLoaded;
                Instance = null;
            }
        }

        private void HandleSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            EnsureEventSystem();
            EnsureLayerRoots();
            ConfigureAuthoredNavigationReferences();
            EnsureButtonPressScaleInstaller();
            ApplyRootCanvasScale();
            ApplyResponsiveLayouts();
            ResetGameCameraViewports();
        }

        /// <summary>
        /// 通过不可变具名路由打开 UI；调用点只能提供本次 configure 与动态 guard。
        /// </summary>
        public UINavigationOperation<T> Open<T>(
            UIRoute<T> route,
            Action<T> configure = null,
            UINavigationGuard guard = default) where T : UIScreen
        {
            if (!route.IsValid)
            {
                UINavigationOperation<T> invalidOperation = new();
                invalidOperation.Complete(UINavigationResultCode.InvalidRoute, UINavigationOperationState.Failed);
                return invalidOperation;
            }

            NavigationKind kind = route.EntryMode switch
            {
                UIEntryMode.ReplaceRoot => NavigationKind.ReplaceRoot,
                UIEntryMode.PushScreen => NavigationKind.PushScreen,
                UIEntryMode.ReplaceTopScreen => NavigationKind.ReplaceTopScreen,
                UIEntryMode.Modal => NavigationKind.ShowModal,
                UIEntryMode.Overlay => NavigationKind.EnsureOverlay,
                _ => throw new ArgumentOutOfRangeException(nameof(route), route.EntryMode, "Unsupported UI entry mode."),
            };

            UINavigationOptions options = new(
                route.Priority,
                route.DuplicatePolicy,
                guard.ExpectedSnapshotVersion,
                guard.ExpectedTop,
                route.ExclusiveRoot);

            return EnqueueScreen(
                kind,
                configure,
                options,
                route.OverlayLifetime,
                route.Id,
                route.ExitPolicy,
                route.RequiresVisibleExitControl);
        }

        /// <summary>
        /// 替换整个根导航栈。新根在 staging 完成配置和 prepare 后才会影响当前栈。
        /// </summary>
        [Obsolete("Production callers must use Open(UIRoute<T>, ...) so entry and exit contracts cannot drift.")]
        public UINavigationOperation<T> ReplaceRoot<T>(
            Action<T> configure = null,
            UINavigationOptions options = default) where T : UIScreen
        {
            return EnqueueScreen<T>(NavigationKind.ReplaceRoot, configure, options, UIOverlayLifetime.Persistent);
        }

        [Obsolete("Production callers must use Open(UIRoute<T>, ...) so entry and exit contracts cannot drift.")]
        public UINavigationOperation<T> PushScreen<T>(
            Action<T> configure = null,
            UINavigationOptions options = default) where T : UIScreen
        {
            return EnqueueScreen<T>(NavigationKind.PushScreen, configure, options, UIOverlayLifetime.Persistent);
        }

        [Obsolete("Production callers must use Open(UIRoute<T>, ...) so entry and exit contracts cannot drift.")]
        public UINavigationOperation<T> ReplaceTopScreen<T>(
            Action<T> configure = null,
            UINavigationOptions options = default) where T : UIScreen
        {
            return EnqueueScreen<T>(NavigationKind.ReplaceTopScreen, configure, options, UIOverlayLifetime.Persistent);
        }

        [Obsolete("Production callers must use Open(UIRoute<T>, ...) so entry and exit contracts cannot drift.")]
        public UINavigationOperation<T> ShowModal<T>(
            Action<T> configure = null,
            UINavigationOptions options = default) where T : UIScreen
        {
            return EnqueueScreen<T>(NavigationKind.ShowModal, configure, options, UIOverlayLifetime.Persistent);
        }

        public UINavigationOperation Close(UIScreen target)
        {
            UINavigationOperation operation = new();
            UINavigationSnapshot snapshot = Snapshot;
            bool targetIsModal = target != null && modalStack.Contains(target);
            UIScreen capturedTop = targetIsModal ? snapshot.TopModal : snapshot.TopScreen;
            NavigationRequest request = new()
            {
                Kind = NavigationKind.Close,
                Operation = operation,
                Target = target,
                CapturedSnapshotVersion = snapshot.Version,
                CapturedTop = capturedTop,
                Options = new UINavigationOptions(UINavigationPriority.Critical, UIDuplicatePolicy.Allow, 0L, null, false),
                Generation = navigationGeneration,
            };
            EnqueueRequest(request);
            return operation;
        }

        public UINavigationOperation ResetNavigation(UIResetScope scope)
        {
            navigationGeneration++;
            long resetGeneration = navigationGeneration;
            CancelRequestsBeforeGeneration(resetGeneration);
            if (activeRequest != null && activeRequest.Generation < resetGeneration)
            {
                activeRequest.CancelRequested = true;
            }

            SetNavigationInputShield(true);

            UINavigationOperation operation = new();
            NavigationRequest request = new()
            {
                Kind = NavigationKind.Reset,
                Operation = operation,
                ResetScope = scope,
                Options = new UINavigationOptions(UINavigationPriority.SceneReset, UIDuplicatePolicy.Allow, 0L, null, false),
                Generation = resetGeneration,
            };

            EnqueueRequest(request);
            return operation;
        }

        [Obsolete("Production callers must use Open(UIRoute<T>, ...) so entry and exit contracts cannot drift.")]
        public UINavigationOperation<T> EnsureOverlay<T>(UIOverlayLifetime lifetime) where T : UIScreen
        {
            return EnqueueScreen<T>(NavigationKind.EnsureOverlay, null, default, lifetime);
        }

        /// <summary>
        /// 兼容 UI 缩放的非导航 API。
        /// </summary>
        public void ApplyUIScale(float uiScale)
        {
            currentUIScale = ClampUIScale(uiScale);
            EnsureLayerRoots();
            ApplyRootCanvasScale();
            ApplyResponsiveLayouts();
        }

        /// <summary>设置屏幕空间 UI 的归一化显示区域，保留现有作者态层和输入坐标。</summary>
        public void ApplyScreenViewport(Rect viewport)
        {
            if (!screenViewport.SetViewport(viewport)) return;
            EnsureLayerRoots();
            ApplyRootCanvasScale();
            ApplyResponsiveLayouts();
        }

        public float ClampUIScale(float uiScale)
        {
            ResolveUIScaleRange(out float min, out float max);
            if (float.IsNaN(uiScale) || float.IsInfinity(uiScale))
            {
                return Mathf.Clamp(FallbackUIScale, min, max);
            }

            return Mathf.Clamp(uiScale, min, max);
        }

        internal void ApplyResponsiveLayouts()
        {
            if (rootCanvas == null || rootCanvas.transform == null)
            {
                return;
            }

            Transform root = rootCanvas.transform;
            Canvas.ForceUpdateCanvases();
            try
            {
                root.GetComponentsInChildren(false, responsiveLayoutFitters);
                for (int i = 0; i < responsiveLayoutFitters.Count; i++)
                {
                    ResponsiveLayoutGroupFitter fitter = responsiveLayoutFitters[i];
                    if (fitter != null && fitter.isActiveAndEnabled && IsTopLevelResponsiveLayoutFitter(fitter.transform, root))
                    {
                        fitter.FitNow();
                    }
                }
            }
            finally
            {
                responsiveLayoutFitters.Clear();
            }

            Canvas.ForceUpdateCanvases();
        }

        private UINavigationOperation<T> EnqueueScreen<T>(
            NavigationKind kind,
            Action<T> configure,
            UINavigationOptions options,
            UIOverlayLifetime overlayLifetime,
            string routeId = null,
            UIExitPolicy exitPolicy = UIExitPolicy.ScreenHandled,
            bool requiresVisibleExitControl = false) where T : UIScreen
        {
            UINavigationOperation<T> operation = new();

            if (options.Priority == UINavigationPriority.Normal && exclusiveBarrier)
            {
                operation.Complete(UINavigationResultCode.RejectedByGuard, UINavigationOperationState.Failed);
                return operation;
            }

            UIScreen existing = FindExistingScreenInTargetLayer(kind, typeof(T), topOnly: false);
            if (options.DuplicatePolicy == UIDuplicatePolicy.Reject &&
                (existing != null || HasOutstandingScreenRequest(kind, typeof(T))))
            {
                operation.Complete(UINavigationResultCode.RejectedDuplicate, UINavigationOperationState.Failed);
                return operation;
            }

            NavigationRequest request = new()
            {
                Kind = kind,
                Operation = operation,
                ScreenType = typeof(T),
                Configure = configure == null ? null : screen => configure((T)screen),
                Options = options,
                OverlayLifetime = overlayLifetime,
                RouteId = routeId,
                ExitPolicy = exitPolicy,
                RequiresVisibleExitControl = requiresVisibleExitControl,
                Generation = navigationGeneration,
            };

            if (options.ExclusiveRoot)
            {
                ActivateExclusiveBarrier();
            }

            EnqueueRequest(request);
            return operation;
        }

        private void EnqueueRequest(NavigationRequest request)
        {
            if (request.Kind == NavigationKind.Reset)
            {
                pendingRequests.Insert(0, request);
                SetNavigationInputShield(true);
                EnsureQueueProcessing();
                return;
            }

            int insertionIndex = pendingRequests.Count;
            while (insertionIndex > 0 &&
                   GetPriorityRank(request.Options.Priority) > GetPriorityRank(pendingRequests[insertionIndex - 1].Options.Priority))
            {
                insertionIndex--;
            }

            pendingRequests.Insert(insertionIndex, request);
            SetNavigationInputShield(true);
            EnsureQueueProcessing();
        }

        private void EnsureQueueProcessing()
        {
            if (queueRunning)
            {
                return;
            }

            // StartCoroutine 可以在返回前推进到首个 yield；因此不能以返回的 Coroutine
            // 句柄作为存活判据，否则同步完成的队列会留下一个失效句柄。
            queueRunning = true;
            StartCoroutine(ProcessQueue());
        }

        private IEnumerator ProcessQueue()
        {
            try
            {
                while (true)
                {
                    if (pendingRequests.Count == 0)
                    {
                        // 保持至少一个调度帧：同步完成的请求不会让 StartCoroutine 在
                        // EnqueueRequest 返回前结束，从而保证同帧的后续请求仍由此队列接管。
                        ReleaseNavigationInputShieldForActiveExclusiveRoot();
                        yield return null;
                        if (pendingRequests.Count == 0)
                        {
                            ReleaseNavigationInputShieldForActiveExclusiveRoot();
                            yield break;
                        }

                        continue;
                    }

                    NavigationRequest request = pendingRequests[0];
                    pendingRequests.RemoveAt(0);
                    activeRequest = request;
                    SetNavigationInputShield(true);
                    yield return ExecuteRequest(request);
                    activeRequest = null;

                    if ((!exclusiveBarrier || exclusiveRoot != null) && !HasPendingResetRequest())
                    {
                        SetNavigationInputShield(false);
                    }
                }
            }
            finally
            {
                activeRequest = null;
                queueRunning = false;
                if ((!exclusiveBarrier || exclusiveRoot != null) && !HasPendingResetRequest())
                {
                    SetNavigationInputShield(false);
                }

                if (pendingRequests.Count > 0)
                {
                    EnsureQueueProcessing();
                }
            }
        }

        private IEnumerator ExecuteRequest(NavigationRequest request)
        {
            if (request.Operation.IsCompleted)
            {
                yield break;
            }

            if (TryCompleteCancelledRequest(request))
            {
                yield break;
            }

            switch (request.Kind)
            {
                case NavigationKind.ReplaceRoot:
                case NavigationKind.PushScreen:
                case NavigationKind.ReplaceTopScreen:
                case NavigationKind.ShowModal:
                case NavigationKind.EnsureOverlay:
                    yield return ExecuteScreenRequest(request);
                    break;
                case NavigationKind.Close:
                    yield return ExecuteCloseRequest(request);
                    break;
                case NavigationKind.Reset:
                    yield return ExecuteResetRequest(request);
                    break;
                default:
                    request.Operation.Complete(UINavigationResultCode.LoadFailed, UINavigationOperationState.Failed);
                    break;
            }

        }

        private IEnumerator ExecuteScreenRequest(NavigationRequest request)
        {
            if (TryCompleteCancelledRequest(request))
            {
                yield break;
            }

            if (!PassesGuards(request))
            {
                request.Operation.Complete(UINavigationResultCode.RejectedByGuard, UINavigationOperationState.Failed);
                yield break;
            }

            UIScreen existing = FindExistingScreenInTargetLayer(request.Kind, request.ScreenType, topOnly: true);
            bool reuseExisting = existing != null &&
                                (request.Options.DuplicatePolicy == UIDuplicatePolicy.ReuseExisting ||
                                 request.Kind == NavigationKind.EnsureOverlay);
            if (reuseExisting)
            {
                if (request.Options.ExclusiveRoot && existing != GetTop(screenStack))
                {
                    request.Operation.Complete(UINavigationResultCode.StaleTarget, UINavigationOperationState.Failed);
                    yield break;
                }

                try
                {
                    existing.__ApplyRouteContract(
                        request.RouteId,
                        request.ExitPolicy,
                        request.RequiresVisibleExitControl);
                    request.Configure?.Invoke(existing);
                }
                catch (Exception exception)
                {
                    request.Operation.Complete(UINavigationResultCode.PrepareFailed, UINavigationOperationState.Failed, existing, exception);
                    yield break;
                }

                if (!existing.__ValidateExitContract(out string reuseExitError))
                {
                    GameDebug.LogError($"[UIManager] {reuseExitError}");
                    request.Operation.Complete(UINavigationResultCode.InvalidExitContract, UINavigationOperationState.Failed, existing);
                    yield break;
                }

                if (TryCompleteCancelledRequest(request))
                {
                    yield break;
                }

                if (request.Options.ExclusiveRoot)
                {
                    exclusiveRoot = existing;
                    exclusiveBarrier = true;
                }

                ReleaseNavigationInputShieldForActiveExclusiveRoot();
                request.Operation.Complete(UINavigationResultCode.Reused, UINavigationOperationState.Active, existing);
                yield break;
            }

            if (request.Options.DuplicatePolicy == UIDuplicatePolicy.ReuseExisting &&
                FindExistingScreenInTargetLayer(request.Kind, request.ScreenType, topOnly: false) != null)
            {
                // 只能原地复用目标层的当前栈顶。被其他界面压住的实例不能在不可见状态下
                // 接收新的业务配置，否则会覆盖其回调并破坏原有导航顺序。
                request.Operation.Complete(UINavigationResultCode.RejectedDuplicate, UINavigationOperationState.Failed);
                yield break;
            }

            if (!TryValidateCreateRoots(request.Kind, out RectTransform destination))
            {
                request.Operation.Complete(UINavigationResultCode.InvalidPrefab, UINavigationOperationState.Failed);
                yield break;
            }

            yield return PrepareScreen(request, destination);
            if (request.Operation.IsCompleted || TryCompleteCancelledRequest(request))
            {
                yield break;
            }

            UIScreen preparedScreen = request.PreparedScreen;
            if (preparedScreen == null)
            {
                yield break;
            }

            // 在真正登记到目标栈之前，实例仍由 request 持有；取消可立即精确释放，
            // 不依赖后续 reset 的 staging 兜底。
            request.Operation.State = UINavigationOperationState.Committing;
            switch (request.Kind)
            {
                case NavigationKind.ReplaceRoot:
                    yield return CommitReplaceRoot(request, preparedScreen, destination);
                    break;
                case NavigationKind.PushScreen:
                    yield return CommitPushScreen(request, preparedScreen, destination);
                    break;
                case NavigationKind.ReplaceTopScreen:
                    yield return CommitReplaceTopScreen(request, preparedScreen, destination);
                    break;
                case NavigationKind.ShowModal:
                    yield return CommitModal(request, preparedScreen, destination);
                    break;
                case NavigationKind.EnsureOverlay:
                    yield return CommitOverlay(request, preparedScreen, destination);
                    break;
            }
        }

        private IEnumerator PrepareScreen(NavigationRequest request, RectTransform destination)
        {
            request.PreparedScreen = null;
            request.Operation.State = UINavigationOperationState.Loading;
            IUIScreenInstanceRequest instanceRequest;
            try
            {
                instanceRequest = instanceProvider.BeginInstantiate(request.ScreenType, stagingLayer);
            }
            catch (Exception exception)
            {
                request.Operation.Complete(UINavigationResultCode.LoadFailed, UINavigationOperationState.Failed, null, exception);
                yield break;
            }

            if (instanceRequest == null)
            {
                request.Operation.Complete(UINavigationResultCode.LoadFailed, UINavigationOperationState.Failed);
                yield break;
            }

            while (!instanceRequest.IsDone)
            {
                yield return null;
            }

            GameObject instance = instanceRequest.Instance;
            if (IsRequestCancellationRequested(request))
            {
                if (instance != null && instanceRequest.Succeeded)
                {
                    ReleaseProviderOwnedInstance(instance);
                }
                else
                {
                    ReleaseFailedInstanceRequest(instanceRequest);
                }

                request.Operation.Complete(UINavigationResultCode.Cancelled, UINavigationOperationState.Cancelled);
                yield break;
            }

            if (!instanceRequest.Succeeded || instance == null)
            {
                Exception exception = instanceRequest.Exception;
                ReleaseFailedInstanceRequest(instanceRequest);
                request.Operation.Complete(UINavigationResultCode.LoadFailed, UINavigationOperationState.Failed, null, exception);
                yield break;
            }

            providerOwnedInstanceIds.Add(instance.GetInstanceID());
            instance.transform.SetParent(stagingLayer, false);
            UIScreen screen = instance.GetComponent(request.ScreenType) as UIScreen;
            if (screen == null)
            {
                ReleaseProviderOwnedInstance(instance);
                request.Operation.Complete(UINavigationResultCode.InvalidPrefab, UINavigationOperationState.Failed);
                yield break;
            }

            bool initialized;
            try
            {
                if (screen.ConfigureBeforeInitialization)
                {
                    request.Configure?.Invoke(screen);
                }
                initialized = screen.__InitForRoute(
                    this,
                    request.RouteId,
                    request.ExitPolicy,
                    request.RequiresVisibleExitControl);
            }
            catch (Exception exception)
            {
                ReleaseProviderOwnedInstance(instance);
                request.Operation.Complete(UINavigationResultCode.PrepareFailed, UINavigationOperationState.Failed, null, exception);
                yield break;
            }

            if (!initialized)
            {
                ReleaseProviderOwnedInstance(instance);
                request.Operation.Complete(UINavigationResultCode.InvalidPrefab, UINavigationOperationState.Failed);
                yield break;
            }

            if (IsRequestCancellationRequested(request))
            {
                ReleaseProviderOwnedInstance(instance);
                request.Operation.Complete(UINavigationResultCode.Cancelled, UINavigationOperationState.Cancelled);
                yield break;
            }

            if (!screen.PreservePrefabRootRectTransform)
            {
                NormalizeRect(instance.transform as RectTransform);
            }

            request.Operation.State = UINavigationOperationState.InitializedHidden;
            try
            {
                if (!screen.ConfigureBeforeInitialization)
                {
                    request.Configure?.Invoke(screen);
                }
            }
            catch (Exception exception)
            {
                ReleaseProviderOwnedInstance(instance);
                request.Operation.Complete(UINavigationResultCode.PrepareFailed, UINavigationOperationState.Failed, null, exception);
                yield break;
            }

            if (IsRequestCancellationRequested(request))
            {
                ReleaseProviderOwnedInstance(instance);
                request.Operation.Complete(UINavigationResultCode.Cancelled, UINavigationOperationState.Cancelled);
                yield break;
            }

            request.Operation.State = UINavigationOperationState.Preparing;
            IEnumerator prepareRoutine = null;
            Exception prepareException = null;
            try
            {
                prepareRoutine = screen.__PrepareForShow();
            }
            catch (Exception exception)
            {
                prepareException = exception;
            }

            if (prepareException != null)
            {
                ReleaseProviderOwnedInstance(instance);
                request.Operation.Complete(UINavigationResultCode.PrepareFailed, UINavigationOperationState.Failed, null, prepareException);
                yield break;
            }

            while (prepareRoutine != null)
            {
                bool hasNext = false;
                prepareException = null;
                try
                {
                    hasNext = prepareRoutine.MoveNext();
                }
                catch (Exception exception)
                {
                    prepareException = exception;
                }

                if (prepareException != null)
                {
                    ReleaseProviderOwnedInstance(instance);
                    request.Operation.Complete(UINavigationResultCode.PrepareFailed, UINavigationOperationState.Failed, null, prepareException);
                    yield break;
                }

                if (!hasNext)
                {
                    break;
                }

                if (IsRequestCancellationRequested(request))
                {
                    ReleaseProviderOwnedInstance(instance);
                    request.Operation.Complete(UINavigationResultCode.Cancelled, UINavigationOperationState.Cancelled);
                    yield break;
                }

                object current = null;
                try
                {
                    current = prepareRoutine.Current;
                }
                catch (Exception exception)
                {
                    prepareException = exception;
                }

                if (prepareException != null)
                {
                    ReleaseProviderOwnedInstance(instance);
                    request.Operation.Complete(UINavigationResultCode.PrepareFailed, UINavigationOperationState.Failed, null, prepareException);
                    yield break;
                }

                yield return current;

                if (IsRequestCancellationRequested(request))
                {
                    ReleaseProviderOwnedInstance(instance);
                    request.Operation.Complete(UINavigationResultCode.Cancelled, UINavigationOperationState.Cancelled);
                    yield break;
                }
            }

            if (IsRequestCancellationRequested(request))
            {
                ReleaseProviderOwnedInstance(instance);
                request.Operation.Complete(UINavigationResultCode.Cancelled, UINavigationOperationState.Cancelled);
                yield break;
            }

            if (!screen.__ValidateExitContract(out string exitContractError))
            {
                GameDebug.LogError($"[UIManager] {exitContractError}");
                ReleaseProviderOwnedInstance(instance);
                request.Operation.Complete(UINavigationResultCode.InvalidExitContract, UINavigationOperationState.Failed);
                yield break;
            }

            request.PreparedScreen = screen;
        }

        private IEnumerator CommitReplaceRoot(NavigationRequest request, UIScreen screen, RectTransform destination)
        {
            List<UIScreen> outgoing = new(modalStack);
            outgoing.AddRange(screenStack);
            if (!TryTransferPreparedScreenToStack(request, screen, destination, screenStack))
            {
                yield break;
            }

            if (request.Options.ExclusiveRoot)
            {
                exclusiveRoot = screen;
                exclusiveBarrier = true;
            }

            DetachTransitionScreens(outgoing);
            yield return CrossFadeScreens(request, screen, outgoing, outgoing);
            CompleteScreenTransition(request, screen);
            ReleaseNavigationInputShieldForActiveExclusiveRoot();
        }

        private IEnumerator CommitPushScreen(NavigationRequest request, UIScreen screen, RectTransform destination)
        {
            List<UIScreen> outgoing = new();
            List<UIScreen> release = new();
            if (request.Options.ExclusiveRoot)
            {
                release.AddRange(modalStack);
                for (int index = 1; index < screenStack.Count; index++)
                    release.Add(screenStack[index]);
                outgoing.AddRange(release);
                if (screenStack.Count > 0)
                    outgoing.Add(screenStack[0]);
            }
            else
            {
                UIScreen previousTop = GetTop(screenStack);
                if (previousTop != null)
                {
                    outgoing.Add(previousTop);
                }
            }

            if (!TryTransferPreparedScreenToStack(request, screen, destination, screenStack))
            {
                yield break;
            }

            if (request.Options.ExclusiveRoot)
            {
                exclusiveRoot = screen;
                exclusiveBarrier = true;
            }

            DetachTransitionScreens(release);
            yield return CrossFadeScreens(request, screen, outgoing, release);
            CompleteScreenTransition(request, screen);
            ReleaseNavigationInputShieldForActiveExclusiveRoot();
        }

        private IEnumerator CommitReplaceTopScreen(NavigationRequest request, UIScreen screen, RectTransform destination)
        {
            UIScreen previousTop = GetTop(screenStack);
            List<UIScreen> outgoing = new();
            if (previousTop != null)
                outgoing.Add(previousTop);
            if (!TryTransferPreparedScreenToStack(request, screen, destination, screenStack))
            {
                yield break;
            }

            DetachTransitionScreens(outgoing);
            yield return CrossFadeScreens(request, screen, outgoing, outgoing);
            CompleteScreenTransition(request, screen);
        }

        private void DetachTransitionScreens(List<UIScreen> screens)
        {
            foreach (UIScreen screen in screens)
                RemoveScreenFromNavigationCollections(screen);
        }

        // Advance both sides in the same transaction; no animation survives cancellation.
        private IEnumerator CrossFadeScreens(NavigationRequest request, UIScreen incoming,
            List<UIScreen> outgoing, List<UIScreen> release)
        {
            foreach (UIScreen screen in release)
                closingScreens.Add(screen);
            try
            {
                request.Operation.State = UINavigationOperationState.Showing;
                yield return RunScreenTransition(request, incoming, outgoing);
            }
            finally
            {
                foreach (UIScreen screen in release)
                {
                    closingScreens.Remove(screen);
                    if (screen == null) continue;
                    screen.__Dispose();
                    ReleaseScreenObject(screen.gameObject);
                }
            }
        }

        private IEnumerator RunScreenTransition(NavigationRequest request, UIScreen incoming, IReadOnlyList<UIScreen> outgoing)
        {
            var routines = new List<IEnumerator>();
            float duration = incoming != null ? incoming.__TransitionDuration(true, defaultShow) : 0f;
            bool ink = incoming != null && incoming.__UsesInk;
            foreach (UIScreen screen in outgoing)
            {
                if (screen == null) continue;
                duration = Mathf.Max(duration, screen.__TransitionDuration(false, defaultHide));
                ink |= screen.__UsesInk;
            }
            ink &= transitionCurtain != null;
            float elapsed = 0f;
            try
            {
                if (ink) { transitionCurtain.gameObject.SetActive(true); transitionCurtain.Sample(0f); }
                foreach (UIScreen screen in outgoing)
                {
                    if (screen == null) continue;
                    ClearSelectionOwnedBy(screen);
                    screen.__SetTransitionInk(ink);
                    routines.Add(screen.__Hide(duration));
                }
                if (incoming != null)
                {
                    incoming.__SetTransitionInk(ink);
                    routines.Add(incoming.__Show(duration));
                }
                while (routines.Count > 0)
                {
                    if (TryCompleteCancelledRequest(request)) yield break;
                    elapsed += UITransitionTime.Delta;
                    if (ink) transitionCurtain.Sample(duration > 0f ? elapsed / duration : 1f);
                    for (int i = 0; i < routines.Count;)
                    {
                        if (routines[i].MoveNext()) i++;
                        else { (routines[i] as IDisposable)?.Dispose(); routines.RemoveAt(i); }
                        if (TryCompleteCancelledRequest(request)) yield break;
                    }
                    if (routines.Count > 0) yield return null;
                }
            }
            finally
            {
                foreach (IEnumerator routine in routines) (routine as IDisposable)?.Dispose();
                if (incoming != null) incoming.__SetTransitionInk(false);
                foreach (UIScreen screen in outgoing) if (screen != null) screen.__SetTransitionInk(false);
                if (ink && transitionCurtain != null) { transitionCurtain.Sample(1f); transitionCurtain.gameObject.SetActive(false); }
            }
        }

        private void CompleteScreenTransition(NavigationRequest request, UIScreen screen)
        {
            if (TryCompleteCancelledRequest(request)) return;
            ReleaseNavigationInputShieldForActiveExclusiveRoot();
            request.Operation.Complete(UINavigationResultCode.Succeeded, UINavigationOperationState.Active, screen);
        }

        private IEnumerator CommitModal(NavigationRequest request, UIScreen screen, RectTransform destination)
        {
            if (TryCompleteCancelledRequest(request))
            {
                yield break;
            }

            if (!TryTransferPreparedScreenToStack(request, screen, destination, modalStack))
            {
                yield break;
            }

            yield return ShowCommittedScreen(request, screen);
        }

        private IEnumerator CommitOverlay(NavigationRequest request, UIScreen screen, RectTransform destination)
        {
            if (TryCompleteCancelledRequest(request))
            {
                yield break;
            }

            if (!TryTransferPreparedScreenToStack(request, screen, destination, overlayStack))
            {
                yield break;
            }

            overlaysByType[request.ScreenType] = new OverlayEntry(screen, request.OverlayLifetime);
            yield return ShowCommittedScreen(request, screen);
        }

        private IEnumerator ShowCommittedScreen(NavigationRequest request, UIScreen screen)
        {
            if (TryCompleteCancelledRequest(request))
            {
                yield break;
            }

            request.Operation.State = UINavigationOperationState.Showing;
            yield return RunScreenTransition(request, screen, Array.Empty<UIScreen>());

            if (TryCompleteCancelledRequest(request))
            {
                yield break;
            }

            ReleaseNavigationInputShieldForActiveExclusiveRoot();
            request.Operation.Complete(UINavigationResultCode.Succeeded, UINavigationOperationState.Active, screen);
        }

        private IEnumerator ExecuteCloseRequest(NavigationRequest request)
        {
            if (TryCompleteCancelledRequest(request))
            {
                yield break;
            }

            UIScreen target = request.Target;
            bool inModalStack = target != null && modalStack.Contains(target);
            bool inScreenStack = target != null && screenStack.Contains(target);
            if (target != null && !inModalStack && !inScreenStack && overlayStack.Contains(target))
            {
                // Overlay 不参与栈顶回退：只移出登记并淡出释放，不触碰 screen/modal 栈。
                request.Operation.State = UINavigationOperationState.Closing;
                RemoveScreenFromNavigationCollections(target);
                yield return HideAndRelease(target, request.Operation, request);
                if (TryCompleteCancelledRequest(request))
                {
                    yield break;
                }

                request.Operation.Complete(UINavigationResultCode.Succeeded, UINavigationOperationState.Disposed, target);
                yield break;
            }

            if (target == null ||
                (inModalStack && GetTop(modalStack) != target) ||
                (inScreenStack && GetTop(screenStack) != target) ||
                (!inModalStack && !inScreenStack))
            {
                request.Operation.Complete(UINavigationResultCode.StaleTarget, UINavigationOperationState.Failed);
                yield break;
            }

            request.Operation.State = UINavigationOperationState.Closing;
            if (inModalStack)
            {
                modalStack.RemoveAt(modalStack.Count - 1);
            }
            else
            {
                screenStack.RemoveAt(screenStack.Count - 1);
            }

            snapshotVersion++;
            UIScreen previousScreen = inScreenStack ? GetTop(screenStack) : null;
            if (previousScreen != null)
            {
                List<UIScreen> outgoing = new() { target };
                yield return CrossFadeScreens(request, previousScreen, outgoing, outgoing);
            }
            else
            {
                yield return HideAndRelease(target, request.Operation, request);
            }
            if (TryCompleteCancelledRequest(request))
            {
                yield break;
            }

            if (exclusiveRoot == target)
            {
                exclusiveRoot = null;
                exclusiveBarrier = false;
            }

            request.Operation.Complete(UINavigationResultCode.Succeeded, UINavigationOperationState.Disposed, target);
        }

        internal bool CanRequestExit(UIScreen target)
        {
            if (target == null)
            {
                return false;
            }

            UIScreen topModal = GetTop(modalStack);
            if (topModal != null)
            {
                return topModal == target;
            }

            return GetTop(screenStack) == target;
        }

        internal void RunExitRequest(UIScreen target, UIExitReason reason)
        {
            if (target != null)
            {
                StartCoroutine(target.__ExecuteExitRequest(reason));
            }
        }

        private IEnumerator ExecuteResetRequest(NavigationRequest request)
        {
            if (TryCompleteCancelledRequest(request))
            {
                yield break;
            }

            request.Operation.State = UINavigationOperationState.Committing;
            yield return HideAndReleaseAll(modalStack, request);
            if (TryCompleteCancelledRequest(request))
            {
                yield break;
            }

            yield return HideAndReleaseAll(screenStack, request);
            if (TryCompleteCancelledRequest(request))
            {
                yield break;
            }

            if (request.ResetScope == UIResetScope.Scene)
            {
                yield return ReleaseSceneScopedOverlays(request);
                if (TryCompleteCancelledRequest(request))
                {
                    yield break;
                }
            }

            ClearResetResiduals();
            exclusiveRoot = null;
            exclusiveBarrier = false;
            request.Operation.Complete(UINavigationResultCode.Succeeded, UINavigationOperationState.Disposed);
        }

        private IEnumerator HideAndReleaseAll(List<UIScreen> stack, NavigationRequest request = null)
        {
            for (int index = stack.Count - 1; index >= 0; index--)
            {
                UIScreen screen = stack[index];
                stack.RemoveAt(index);
                snapshotVersion++;
                yield return HideAndRelease(screen, null, request);
                if (TryCompleteCancelledRequest(request))
                {
                    yield break;
                }
            }
        }

        private IEnumerator HideAndReleaseScreensAboveBottomRoot(UINavigationOperation operation, NavigationRequest request = null)
        {
            for (int index = screenStack.Count - 1; index > 0; index--)
            {
                UIScreen screen = screenStack[index];
                screenStack.RemoveAt(index);
                snapshotVersion++;
                yield return HideAndRelease(screen, operation, request);
                if (TryCompleteCancelledRequest(request))
                {
                    yield break;
                }
            }
        }

        private IEnumerator ReleaseSceneScopedOverlays(NavigationRequest request = null)
        {
            List<Type> releaseTypes = new();
            foreach (KeyValuePair<Type, OverlayEntry> pair in overlaysByType)
            {
                if (pair.Value != null && pair.Value.Lifetime == UIOverlayLifetime.SceneScoped)
                {
                    releaseTypes.Add(pair.Key);
                }
            }

            for (int index = 0; index < releaseTypes.Count; index++)
            {
                Type type = releaseTypes[index];
                if (!overlaysByType.TryGetValue(type, out OverlayEntry entry))
                {
                    continue;
                }

                overlaysByType.Remove(type);
                overlayStack.Remove(entry.Screen);
                snapshotVersion++;
                yield return HideAndRelease(entry.Screen, null, request);
                if (TryCompleteCancelledRequest(request))
                {
                    yield break;
                }
            }
        }

        private void ClearResetResiduals()
        {
            HashSet<UIScreen> disposedScreens = new();
            if (stagingLayer != null)
            {
                for (int index = stagingLayer.childCount - 1; index >= 0; index--)
                {
                    Transform root = stagingLayer.GetChild(index);
                    if (root == null)
                    {
                        continue;
                    }

                    UIScreen[] screens = root.GetComponentsInChildren<UIScreen>(true);
                    for (int screenIndex = 0; screenIndex < screens.Length; screenIndex++)
                    {
                        DisposeResetResidual(screens[screenIndex], disposedScreens, false);
                    }

                    ReleaseScreenObject(root.gameObject);
                }
            }

            List<UIScreen> closingSnapshot = new(closingScreens);
            for (int index = 0; index < closingSnapshot.Count; index++)
            {
                DisposeResetResidual(closingSnapshot[index], disposedScreens, true);
            }

            closingScreens.Clear();
        }

        private void DisposeResetResidual(UIScreen screen, HashSet<UIScreen> disposedScreens, bool releaseObject)
        {
            if (screen == null || !disposedScreens.Add(screen))
            {
                return;
            }

            RemoveScreenFromNavigationCollections(screen);
            closingScreens.Remove(screen);
            ClearSelectionOwnedBy(screen);
            screen.__Dispose();
            if (releaseObject)
            {
                ReleaseScreenObject(screen.gameObject);
            }
        }

        private void RemoveScreenFromNavigationCollections(UIScreen screen)
        {
            bool changed = screenStack.Remove(screen);
            changed |= modalStack.Remove(screen);
            changed |= overlayStack.Remove(screen);

            List<Type> matchingOverlayTypes = new();
            foreach (KeyValuePair<Type, OverlayEntry> pair in overlaysByType)
            {
                if (pair.Value != null && pair.Value.Screen == screen)
                {
                    matchingOverlayTypes.Add(pair.Key);
                }
            }

            for (int index = 0; index < matchingOverlayTypes.Count; index++)
            {
                overlaysByType.Remove(matchingOverlayTypes[index]);
                changed = true;
            }

            if (changed)
            {
                snapshotVersion++;
            }
        }

        private IEnumerator HideAndRelease(UIScreen screen, UINavigationOperation operation, NavigationRequest request = null)
        {
            if (screen == null)
            {
                yield break;
            }

            closingScreens.Add(screen);
            if (operation != null)
            {
                operation.State = UINavigationOperationState.Hiding;
            }

            ClearSelectionOwnedBy(screen);
            try
            {
                yield return RunScreenTransition(request, null, new[] { screen });
            }
            finally
            {
                closingScreens.Remove(screen);
                if (screen != null) { screen.__Dispose(); ReleaseScreenObject(screen.gameObject); }
            }
        }

        private IEnumerator HideScreen(UIScreen screen, UINavigationOperation operation, NavigationRequest request = null)
        {
            if (screen == null)
            {
                yield break;
            }

            if (operation != null)
            {
                operation.State = UINavigationOperationState.Hiding;
            }

            ClearSelectionOwnedBy(screen);
            yield return RunScreenTransition(request, null, new[] { screen });
        }

        private IEnumerator ShowExistingScreen(UIScreen screen, UINavigationOperation operation, NavigationRequest request = null)
        {
            if (screen == null)
            {
                yield break;
            }

            if (operation != null)
            {
                operation.State = UINavigationOperationState.Showing;
            }

            yield return RunScreenTransition(request, screen, Array.Empty<UIScreen>());
        }

        private void MovePreparedToDestination(UIScreen screen, RectTransform destination)
        {
            screen.transform.SetParent(destination, false);
            if (!screen.PreservePrefabRootRectTransform)
            {
                NormalizeRect(screen.transform as RectTransform);
            }
        }

        private bool TryTransferPreparedScreenToStack(
            NavigationRequest request,
            UIScreen screen,
            RectTransform destination,
            List<UIScreen> destinationStack)
        {
            if (screen == null || destinationStack == null || TryCompleteCancelledRequest(request))
            {
                return false;
            }

            MovePreparedToDestination(screen, destination);
            if (TryCompleteCancelledRequest(request))
            {
                return false;
            }

            destinationStack.Add(screen);
            request.PreparedScreen = null;
            snapshotVersion++;
            return true;
        }

        private bool TryValidateCreateRoots(NavigationKind kind, out RectTransform destination)
        {
            destination = GetDestinationLayer(kind);
            if (destination == null || stagingLayer == null || stagingCanvasGroup == null || navigationInputShield == null)
            {
                return false;
            }

            ConfigureAuthoredNavigationReferences();
            return true;
        }

        private bool PassesGuards(NavigationRequest request)
        {
            if (request.Options.ExpectedSnapshotVersion != 0L && request.Options.ExpectedSnapshotVersion != snapshotVersion)
            {
                return false;
            }

            if (request.Options.ExpectedTop != null && request.Options.ExpectedTop != GetTopForRequest(request.Kind))
            {
                return false;
            }

            return !(request.Options.Priority == UINavigationPriority.Normal && exclusiveBarrier);
        }

        private UIScreen GetTopForRequest(NavigationKind kind)
        {
            return kind == NavigationKind.ShowModal ? GetTop(modalStack) : GetTop(screenStack);
        }

        private UIScreen FindExistingScreenInTargetLayer(NavigationKind kind, Type screenType, bool topOnly)
        {
            if (screenType == null)
            {
                return null;
            }

            if (kind == NavigationKind.EnsureOverlay)
            {
                return overlaysByType.TryGetValue(screenType, out OverlayEntry entry) && entry.Screen != null
                    ? entry.Screen
                    : null;
            }

            List<UIScreen> targetStack = kind == NavigationKind.ShowModal ? modalStack : screenStack;
            if (topOnly)
            {
                UIScreen top = GetTop(targetStack);
                return top != null && screenType.IsInstanceOfType(top) ? top : null;
            }

            for (int index = targetStack.Count - 1; index >= 0; index--)
            {
                UIScreen screen = targetStack[index];
                if (screen != null && screenType.IsInstanceOfType(screen))
                {
                    return screen;
                }
            }

            return null;
        }

        private bool HasOutstandingScreenRequest(NavigationKind kind, Type screenType)
        {
            if (activeRequest != null &&
                activeRequest.Generation == navigationGeneration &&
                !activeRequest.CancelRequested &&
                activeRequest.ScreenType == screenType &&
                TargetsSameNavigationLayer(activeRequest.Kind, kind) &&
                !activeRequest.Operation.IsCompleted)
            {
                return true;
            }

            for (int index = 0; index < pendingRequests.Count; index++)
            {
                NavigationRequest request = pendingRequests[index];
                if (request.Generation == navigationGeneration &&
                    !request.CancelRequested &&
                    request.ScreenType == screenType &&
                    TargetsSameNavigationLayer(request.Kind, kind) &&
                    !request.Operation.IsCompleted)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TargetsSameNavigationLayer(NavigationKind left, NavigationKind right)
        {
            if (left == NavigationKind.EnsureOverlay || right == NavigationKind.EnsureOverlay)
            {
                return left == NavigationKind.EnsureOverlay && right == NavigationKind.EnsureOverlay;
            }

            if (left == NavigationKind.ShowModal || right == NavigationKind.ShowModal)
            {
                return left == NavigationKind.ShowModal && right == NavigationKind.ShowModal;
            }

            return IsScreenNavigationKind(left) && IsScreenNavigationKind(right);
        }

        private static bool IsScreenNavigationKind(NavigationKind kind)
        {
            return kind == NavigationKind.ReplaceRoot ||
                   kind == NavigationKind.PushScreen ||
                   kind == NavigationKind.ReplaceTopScreen;
        }

        private bool IsRequestCancellationRequested(NavigationRequest request)
        {
            return request != null &&
                   (request.CancelRequested || request.Generation != navigationGeneration);
        }

        private bool TryCompleteCancelledRequest(NavigationRequest request)
        {
            if (!IsRequestCancellationRequested(request))
            {
                return false;
            }

            ReleasePreparedScreen(request);
            request.Operation.Complete(UINavigationResultCode.Cancelled, UINavigationOperationState.Cancelled);
            return true;
        }

        private void ReleasePreparedScreen(NavigationRequest request)
        {
            if (request == null || request.PreparedScreen == null)
            {
                return;
            }

            UIScreen preparedScreen = request.PreparedScreen;
            request.PreparedScreen = null;
            ReleaseProviderOwnedInstance(preparedScreen.gameObject);
        }

        private void CancelRequestsBeforeGeneration(long generation)
        {
            for (int index = pendingRequests.Count - 1; index >= 0; index--)
            {
                NavigationRequest request = pendingRequests[index];
                if (request.Generation >= generation)
                {
                    continue;
                }

                pendingRequests.RemoveAt(index);
                request.CancelRequested = true;
                ReleasePreparedScreen(request);
                request.Operation.Complete(UINavigationResultCode.Cancelled, UINavigationOperationState.Cancelled);
            }
        }

        private bool HasPendingResetRequest()
        {
            if (activeRequest != null &&
                activeRequest.Kind == NavigationKind.Reset &&
                !activeRequest.Operation.IsCompleted)
            {
                return true;
            }

            for (int index = 0; index < pendingRequests.Count; index++)
            {
                NavigationRequest request = pendingRequests[index];
                if (request.Kind == NavigationKind.Reset && !request.Operation.IsCompleted)
                {
                    return true;
                }
            }

            return false;
        }

        private static void ReleaseFailedInstanceRequest(IUIScreenInstanceRequest request)
        {
            if (request is AddressablesUIScreenInstanceRequest addressablesRequest)
            {
                addressablesRequest.ReleaseFailedHandleOnce();
            }
        }

        private void CancelQueuedNormalRequests()
        {
            for (int index = pendingRequests.Count - 1; index >= 0; index--)
            {
                NavigationRequest request = pendingRequests[index];
                if (request.Options.Priority != UINavigationPriority.Normal)
                {
                    continue;
                }

                pendingRequests.RemoveAt(index);
                request.Operation.Complete(UINavigationResultCode.Cancelled, UINavigationOperationState.Cancelled);
            }
        }

        private void ActivateExclusiveBarrier()
        {
            exclusiveBarrier = true;
            SetNavigationInputShield(true);
            CancelQueuedNormalRequests();
            if (activeRequest != null && activeRequest.Options.Priority == UINavigationPriority.Normal &&
                (int)activeRequest.Operation.State < (int)UINavigationOperationState.Committing)
            {
                activeRequest.CancelRequested = true;
            }
        }

        private void ReleaseProviderOwnedInstance(GameObject instance)
        {
            if (instance == null)
            {
                return;
            }

            providerOwnedInstanceIds.Add(instance.GetInstanceID());
            ReleaseScreenObject(instance);
        }

        private void ReleaseScreenObject(GameObject instance)
        {
            if (instance == null)
            {
                return;
            }

            int instanceId = instance.GetInstanceID();
            if (!releasedInstanceIds.Add(instanceId))
            {
                return;
            }

            if (providerOwnedInstanceIds.Remove(instanceId))
            {
                instanceProvider.Release(instance);
                return;
            }

            DestroyScreenObject(instance);
        }

        private static void DestroyScreenObject(GameObject target)
        {
            if (target == null)
            {
                return;
            }

            if (Application.isPlaying)
            {
                Destroy(target);
            }
            else
            {
                DestroyImmediate(target);
            }
        }

        private static UIScreen GetTop(IList<UIScreen> stack)
        {
            return stack != null && stack.Count > 0 ? stack[stack.Count - 1] : null;
        }

        private RectTransform GetDestinationLayer(NavigationKind kind)
        {
            return kind switch
            {
                NavigationKind.ShowModal => layerModal,
                NavigationKind.EnsureOverlay => layerOverlay,
                _ => layerScreen,
            };
        }

        private static int GetPriorityRank(UINavigationPriority priority)
        {
            return priority switch
            {
                UINavigationPriority.SceneReset => 2,
                UINavigationPriority.Critical => 1,
                _ => 0,
            };
        }

        private void ConfigureAuthoredNavigationReferences()
        {
            ConfigureHiddenCanvasGroup(stagingCanvasGroup);
            // 独占根仍拦截普通导航，但已提交的独占界面必须能接收自己的按钮输入。
            if (activeRequest != null ||
                HasPendingResetRequest() ||
                ((exclusiveBarrier || queueRunning) && exclusiveRoot == null))
            {
                SetNavigationInputShield(true);
                return;
            }

            ConfigureHiddenCanvasGroup(navigationInputShield);
        }

        private void SetNavigationInputShield(bool enabled)
        {
            if (navigationInputShield == null)
            {
                return;
            }

            navigationInputShield.alpha = 0f;
            navigationInputShield.interactable = enabled;
            navigationInputShield.blocksRaycasts = enabled;
        }

        private void ReleaseNavigationInputShieldForActiveExclusiveRoot()
        {
            if (exclusiveRoot == null || pendingRequests.Count > 0 || HasPendingResetRequest())
            {
                return;
            }

            // exclusiveBarrier 的导航保护与全屏射线屏蔽是两件事；提交完成后只保留前者。
            SetNavigationInputShield(false);
        }

        private static void ConfigureHiddenCanvasGroup(CanvasGroup canvasGroup)
        {
            if (canvasGroup == null)
            {
                return;
            }

            canvasGroup.alpha = 0f;
            canvasGroup.interactable = false;
            canvasGroup.blocksRaycasts = false;
        }

        private void CacheRootCanvasScaler()
        {
            if (rootCanvas == null)
            {
                rootCanvasScaler = null;
                hasRootCanvasBaseReferenceResolution = false;
                return;
            }

            if (rootCanvasScaler == null || rootCanvasScaler.gameObject != rootCanvas.gameObject)
            {
                rootCanvasScaler = rootCanvas.GetComponent<CanvasScaler>();
                hasRootCanvasBaseReferenceResolution = false;
            }

            if (rootCanvasScaler == null || hasRootCanvasBaseReferenceResolution)
            {
                return;
            }

            Vector2 capturedResolution = rootCanvasScaler.referenceResolution;
            if (capturedResolution.x <= 0f || capturedResolution.y <= 0f)
            {
                capturedResolution = new Vector2(1920f, 1080f);
            }

            rootCanvasBaseReferenceResolution = capturedResolution;
            rootCanvasBaseScaleFactor = Mathf.Max(0.0001f, rootCanvasScaler.scaleFactor);
            hasRootCanvasBaseReferenceResolution = true;
        }

        private void EnsureLayerRoots()
        {
            if (rootCanvas == null)
            {
                return;
            }

            CacheRootCanvasScaler();
            EnsureLayerRootParent(layerScreen);
            EnsureLayerRootParent(layerModal);
            EnsureLayerRootParent(layerOverlay);
            EnsureLayerRootParent(layerToast);
            EnsureLayerRootParent(stagingLayer);
            if (navigationInputShield != null)
            {
                EnsureLayerRootParent(navigationInputShield.transform as RectTransform);
            }
        }

        private void EnsureLayerRootParent(RectTransform layerRoot)
        {
            if (layerRoot == null || rootCanvas == null)
            {
                return;
            }

            if (layerRoot.parent != rootCanvas.transform)
            {
                layerRoot.SetParent(rootCanvas.transform, false);
            }

            NormalizeRect(layerRoot);
            screenViewport.ApplyToLayer(layerRoot);
            layerRoot.SetAsLastSibling();
        }

        private void ApplyRootCanvasScale()
        {
            CacheRootCanvasScaler();
            if (rootCanvasScaler == null || !hasRootCanvasBaseReferenceResolution)
            {
                return;
            }

            float uiScale = Mathf.Max(0.0001f, currentUIScale);
            if (rootCanvasScaler.uiScaleMode == CanvasScaler.ScaleMode.ScaleWithScreenSize)
            {
                rootCanvasScaler.referenceResolution = screenViewport.AdjustReferenceResolution(rootCanvasBaseReferenceResolution / uiScale);
            }
            else if (rootCanvasScaler.uiScaleMode == CanvasScaler.ScaleMode.ConstantPixelSize)
            {
                rootCanvasScaler.scaleFactor = rootCanvasBaseScaleFactor * uiScale;
            }
        }

        private void ResolveUIScaleRange(out float min, out float max)
        {
            min = Mathf.Max(0.1f, minUIScale);
            max = Mathf.Max(0.1f, maxUIScale);
            if (max < min)
            {
                (min, max) = (max, min);
            }
        }

        private static void NormalizeRect(RectTransform rectTransform)
        {
            if (rectTransform == null)
            {
                return;
            }

            rectTransform.anchorMin = Vector2.zero;
            rectTransform.anchorMax = Vector2.one;
            rectTransform.offsetMin = Vector2.zero;
            rectTransform.offsetMax = Vector2.zero;
            rectTransform.localScale = Vector3.one;
        }

        private static bool IsTopLevelResponsiveLayoutFitter(Transform candidate, Transform subtreeRoot)
        {
            if (candidate == null || subtreeRoot == null)
            {
                return false;
            }

            Transform current = candidate.parent;
            while (current != null && current != subtreeRoot.parent)
            {
                if (current != candidate && current.GetComponent<ResponsiveLayoutGroupFitter>() != null)
                {
                    return false;
                }

                if (current == subtreeRoot)
                {
                    break;
                }

                current = current.parent;
            }

            return true;
        }

        private static void ClearSelectionOwnedBy(UIScreen screen)
        {
            if (screen == null || UnityEventSystem.current == null || UnityEventSystem.current.currentSelectedGameObject == null)
            {
                return;
            }

            if (UnityEventSystem.current.currentSelectedGameObject.transform.IsChildOf(screen.transform))
            {
                UnityEventSystem.current.SetSelectedGameObject(null);
            }
        }

        private static void ResetGameCameraViewports()
        {
            Camera[] cameras = Camera.allCameras;
            for (int index = 0; index < cameras.Length; index++)
            {
                if (cameras[index] != null && cameras[index].cameraType == CameraType.Game)
                {
                    cameras[index].rect = new Rect(0f, 0f, 1f, 1f);
                }
            }
        }

        private static void EnsureEventSystem()
        {
            UnityEventSystem[] eventSystems = FindObjectsByType<UnityEventSystem>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            UnityEventSystem primary = null;
            for (int index = 0; index < eventSystems.Length; index++)
            {
                UnityEventSystem eventSystem = eventSystems[index];
                if (eventSystem == null)
                {
                    continue;
                }

                if (primary == null)
                {
                    primary = eventSystem;
                }
                else
                {
                    Destroy(eventSystem.gameObject);
                }
            }

            if (primary == null)
            {
                primary = CreateEventSystem();
            }

            ConfigureInputModule(primary.gameObject);
            DontDestroyOnLoad(primary.gameObject);
        }

        private static UnityEventSystem CreateEventSystem()
        {
            GameObject root = new("EventSystem", typeof(UnityEventSystem));
            return root.GetComponent<UnityEventSystem>();
        }

        private static void ConfigureInputModule(GameObject eventSystemObject)
        {
            if (eventSystemObject == null)
            {
                return;
            }

            StandaloneInputModule standaloneModule = eventSystemObject.GetComponent<StandaloneInputModule>();
#if ENABLE_INPUT_SYSTEM
            if (standaloneModule != null)
            {
                Destroy(standaloneModule);
            }

            if (eventSystemObject.GetComponent<InputSystemUIInputModule>() == null)
            {
                eventSystemObject.AddComponent<InputSystemUIInputModule>();
            }
#else
            if (standaloneModule == null)
            {
                eventSystemObject.AddComponent<StandaloneInputModule>();
            }
#endif
        }

        private void EnsureButtonPressScaleInstaller()
        {
            if (rootCanvas == null)
            {
                buttonPressScaleInstaller = null;
                return;
            }

            if (buttonPressScaleInstaller == null || buttonPressScaleInstaller.gameObject != rootCanvas.gameObject)
            {
                buttonPressScaleInstaller = rootCanvas.GetComponent<UIButtonPressScaleAutoInstaller>();
                if (buttonPressScaleInstaller == null)
                {
                    buttonPressScaleInstaller = rootCanvas.gameObject.AddComponent<UIButtonPressScaleAutoInstaller>();
                }
            }

            buttonPressScaleInstaller.SetRoot(rootCanvas);
        }

        private static string GetPrefabAddress(Type screenType)
        {
            UIPrefabAttribute attribute = screenType?.GetCustomAttribute<UIPrefabAttribute>();
            return attribute != null && !string.IsNullOrEmpty(attribute.Path)
                ? attribute.Path
                : $"UI/{screenType?.Name}";
        }
    }
}
