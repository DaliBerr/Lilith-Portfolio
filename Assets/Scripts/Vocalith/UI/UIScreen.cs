using System;
using System.Collections;
using System.Collections.Generic;
using Vocalith.Logging;
using UnityEngine;
using UnityEngine.UI;

namespace Vocalith.UI
{
    /// <summary>
    /// 由 <see cref="UIManager"/> 独占驱动的界面生命周期基类。
    /// Prefab 必须自带 CanvasGroup；运行时绝不补建 UI 组件或容器。
    /// </summary>
    [RequireComponent(typeof(RectTransform))]
    [DisallowMultipleComponent]
    public abstract class UIScreen : MonoBehaviour
    {
        [Header("Auto")]
        [SerializeField] protected CanvasGroup canvasGroup;
        [SerializeField] private Button exitControl;
        [SerializeField] private UIScreenMotion transitionMotion;
        private bool transitionUsesInk;

        private string routeId;
        private UIExitPolicy exitPolicy = UIExitPolicy.SystemOnly;
        private bool requiresVisibleExitControl;
        private bool isExitPending;

        public virtual bool PreservePrefabRootRectTransform => false;

        /// <summary>Opt in when initialization consumes the route's supplied data.</summary>
        public virtual bool ConfigureBeforeInitialization => false;

        /// <summary>
        /// Blocking 会在显示完成后接收 UI 射线；Passthrough 适用于不应拦截底层输入的 Overlay。
        /// </summary>
        public virtual UIInputMode InputMode => UIInputMode.Blocking;
        public string RouteId => routeId;
        public UIExitPolicy ExitPolicy => exitPolicy;
        public bool RequiresVisibleExitControl => requiresVisibleExitControl;
        public bool IsExitPending => isExitPending;
        public Button ExitControl => exitControl;

        protected bool isVisible;
        protected UIManager ui;

        protected virtual void OnBeforeShow() { }
        protected virtual void OnAfterShow() { }
        protected virtual void OnBeforeHide() { }
        protected virtual void OnAfterHide() { }
        protected virtual void OnManagerInitialized() { }
        protected virtual void OnManagerShowing() { }
        protected virtual void OnManagerHidden() { }
        protected virtual void OnManagerDisposed() { }
        protected virtual void OnInit() { }
        protected virtual void OnExitOperationFailed(UINavigationOperation operation) { }

        /// <summary>
        /// ScreenHandled / OwnerHandled 页面在这里实现自己的确认、业务取消或 Flow 委托。
        /// </summary>
        protected virtual IEnumerator OnCustomExitRequested(UIExitReason reason)
        {
            GameDebug.LogError($"[{GetType().Name}] Route '{routeId}' declares {exitPolicy} but does not handle exit reason {reason}.");
            yield break;
        }

        /// <summary>
        /// 在事务 commit 前执行。派生类应把异步资源加载、数据重建和校验放在这里，
        /// 而不是覆盖显示/隐藏转换。
        /// </summary>
        protected virtual IEnumerator OnPrepareForShow()
        {
            yield break;
        }

        /// <summary>
        /// 仅供 UIManager 调用。返回 false 表示 Prefab 不满足冻结 contract。
        /// </summary>
        internal bool __Init(UIManager manager)
        {
            // 兼容旧测试和嵌入式手工初始化入口；生产导航必须通过具名路由显式冻结策略。
            return __InitForRoute(manager, null, UIExitPolicy.ScreenHandled, false);
        }

        internal bool __InitForRoute(
            UIManager manager,
            string activeRouteId,
            UIExitPolicy activeExitPolicy,
            bool activeRouteRequiresVisibleExitControl)
        {
            ui = manager;
            __ApplyRouteContract(activeRouteId, activeExitPolicy, activeRouteRequiresVisibleExitControl);
            if (canvasGroup == null)
            {
                canvasGroup = GetComponent<CanvasGroup>();
            }

            if (canvasGroup == null)
            {
                return false;
            }

            canvasGroup.alpha = 0f;
            canvasGroup.interactable = false;
            canvasGroup.blocksRaycasts = false;
            isVisible = false;
            OnManagerInitialized();
            OnInit();
            return true;
        }

        internal void __ApplyRouteContract(
            string activeRouteId,
            UIExitPolicy activeExitPolicy,
            bool activeRouteRequiresVisibleExitControl)
        {
            routeId = activeRouteId;
            exitPolicy = activeExitPolicy;
            requiresVisibleExitControl = activeRouteRequiresVisibleExitControl;
            isExitPending = false;
        }

        internal bool __ValidateExitContract(out string error)
        {
            error = null;
            if (!requiresVisibleExitControl)
            {
                return true;
            }

            if (exitControl == null)
            {
                error = $"Route '{routeId}' requires a visible exit control, but {GetType().Name} did not register one.";
                return false;
            }

            if (!exitControl.enabled || !exitControl.interactable)
            {
                error = $"Route '{routeId}' exit control '{exitControl.name}' is disabled or not interactable.";
                return false;
            }

            Transform current = exitControl.transform;
            while (current != null)
            {
                if (!current.gameObject.activeSelf)
                {
                    error = $"Route '{routeId}' exit control '{exitControl.name}' is inside an inactive authored subtree.";
                    return false;
                }

                if (current == transform)
                {
                    return true;
                }

                current = current.parent;
            }

            error = $"Route '{routeId}' exit control '{exitControl.name}' does not belong to {GetType().Name}.";
            return false;
        }

        public bool TryRequestExit(UIExitReason reason)
        {
            if (exitPolicy == UIExitPolicy.SystemOnly || isExitPending || ui == null || !ui.CanRequestExit(this))
            {
                return false;
            }

            isExitPending = true;
            ui.RunExitRequest(this, reason);
            return true;
        }

        internal IEnumerator __ExecuteExitRequest(UIExitReason reason)
        {
            IEnumerator routine = null;
            try
            {
                routine = exitPolicy == UIExitPolicy.CloseSelf
                    ? CloseSelfForExitRequest()
                    : OnCustomExitRequested(reason);
            }
            catch (Exception exception)
            {
                LogExitHandlerException(reason, exception);
            }

            if (routine != null)
            {
                IEnumerator guardedRoutine = RunGuardedExitRoutine(routine, reason);
                while (guardedRoutine.MoveNext())
                {
                    yield return guardedRoutine.Current;
                }
            }

            if (this != null)
            {
                isExitPending = false;
            }
        }

        private IEnumerator RunGuardedExitRoutine(IEnumerator root, UIExitReason reason)
        {
            Stack<IEnumerator> stack = new();
            stack.Push(root);

            while (stack.Count > 0)
            {
                IEnumerator currentRoutine = stack.Peek();
                object yielded = null;
                bool movedNext = false;
                Exception failure = null;

                try
                {
                    movedNext = currentRoutine.MoveNext();
                    if (movedNext)
                    {
                        yielded = currentRoutine.Current;
                    }
                }
                catch (Exception exception)
                {
                    failure = exception;
                }

                if (failure != null)
                {
                    LogExitHandlerException(reason, failure);
                    DisposeExitRoutineStack(stack);
                    yield break;
                }

                if (!movedNext)
                {
                    stack.Pop();
                    (currentRoutine as IDisposable)?.Dispose();
                    continue;
                }

                if (yielded is IEnumerator nestedRoutine)
                {
                    stack.Push(nestedRoutine);
                    continue;
                }

                yield return yielded;
            }
        }

        private void LogExitHandlerException(UIExitReason reason, Exception exception)
        {
            GameDebug.LogError(
                $"[{GetType().Name}] Exit handler threw. Route={routeId}, Reason={reason}, Exception={exception}");
        }

        private static void DisposeExitRoutineStack(Stack<IEnumerator> stack)
        {
            while (stack.Count > 0)
            {
                (stack.Pop() as IDisposable)?.Dispose();
            }
        }

        private IEnumerator CloseSelfForExitRequest()
        {
            UINavigationOperation operation = ui.Close(this);
            yield return operation;
            if (!operation.Succeeded && this != null)
            {
                ReportExitOperationFailure(operation);
            }
        }

        internal IEnumerator __PrepareForShow()
        {
            IEnumerator routine = OnPrepareForShow();
            while (routine != null && routine.MoveNext())
            {
                yield return routine.Current;
            }
        }

        internal IEnumerator __Show(float fade)
        {
            if (canvasGroup == null)
            {
                yield break;
            }

            OnBeforeShow();
            gameObject.SetActive(true);
            ui?.ApplyResponsiveLayouts();
            canvasGroup.alpha = 0f;
            canvasGroup.interactable = false;
            canvasGroup.blocksRaycasts = false;
            isVisible = true;
            OnManagerShowing();
            transitionMotion?.Begin();
            try
            {
                transitionMotion?.Sample(0f, true);
                if (fade > 0f)
                {
                    float elapsed = 0f;
                    while (elapsed < fade)
                    {
                        elapsed += UITransitionTime.Delta;
                        float progress = Mathf.Clamp01(elapsed / fade);
                        canvasGroup.alpha = transitionUsesInk ? (progress < .5f ? 0f : 1f) : Mathf.Clamp01(progress * (transitionMotion != null ? 2.5f : 1f));
                        transitionMotion?.Sample(progress, true);
                        yield return null;
                    }
                }
            }
            finally { transitionMotion?.Restore(); }

            canvasGroup.alpha = 1f;
            bool acceptsInput = InputMode == UIInputMode.Blocking;
            canvasGroup.interactable = acceptsInput;
            canvasGroup.blocksRaycasts = acceptsInput;
            OnAfterShow();
            ui?.ApplyResponsiveLayouts();
        }

        internal IEnumerator __Hide(float fade)
        {
            if (canvasGroup == null)
            {
                yield break;
            }

            OnBeforeHide();
            canvasGroup.interactable = false;
            canvasGroup.blocksRaycasts = false;
            isVisible = false;

            transitionMotion?.Begin();
            try
            {
                if (fade > 0f)
                {
                    float elapsed = 0f;
                    float startAlpha = canvasGroup.alpha;
                    while (elapsed < fade)
                    {
                        elapsed += UITransitionTime.Delta;
                        float progress = Mathf.Clamp01(elapsed / fade);
                        canvasGroup.alpha = transitionUsesInk ? (progress < .5f ? startAlpha : 0f) : Mathf.Lerp(startAlpha, 0f, progress);
                        transitionMotion?.Sample(progress, false);
                        yield return null;
                    }
                }
            }
            finally { transitionMotion?.Restore(); }

            canvasGroup.alpha = 0f;
            gameObject.SetActive(false);
            OnAfterHide();
            OnManagerHidden();
        }

        internal void __Dispose()
        {
            isExitPending = false;
            transitionMotion?.Restore();
            transitionUsesInk = false;
            OnManagerDisposed();
        }

        internal bool __UsesInk => transitionMotion != null && transitionMotion.Style == UIScreenMotionStyle.Ink;
        internal float __TransitionDuration(bool showing, float fallback) => transitionMotion != null ? transitionMotion.Duration(showing) : fallback;
        internal void __SetTransitionInk(bool value) => transitionUsesInk = value;

        protected void RegisterExitControl(Button control)
        {
            exitControl = control;
        }

        protected void ReportExitOperationFailure(UINavigationOperation operation)
        {
            if (operation == null)
            {
                return;
            }

            GameDebug.LogError(
                $"[{GetType().Name}] Exit failed. Route={routeId}, RequestId={operation.RequestId}, " +
                $"State={operation.State}, Result={operation.ResultCode}.");
            OnExitOperationFailed(operation);
        }

        protected Transform FindInContentSafeFrame(string relativePath)
        {
            Transform target = transform.Find(relativePath);
            return target != null ? target : transform.Find("Content Safe Frame/" + relativePath);
        }
    }
}
