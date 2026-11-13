using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using UnityEngine;

namespace Vocalith.UI
{
    public enum UINavigationOperationState
    {
        Queued,
        Loading,
        InitializedHidden,
        Preparing,
        Committing,
        Showing,
        Active,
        Hiding,
        Suspended,
        Closing,
        Disposed,
        Failed,
        Cancelled,
    }

    public enum UINavigationResultCode
    {
        Succeeded,
        Reused,
        RejectedDuplicate,
        RejectedByGuard,
        StaleTarget,
        Cancelled,
        LoadFailed,
        InvalidPrefab,
        InvalidRoute,
        InvalidExitContract,
        PrepareFailed,
    }

    public enum UINavigationPriority
    {
        Normal,
        Critical,
        SceneReset,
    }

    public enum UIDuplicatePolicy
    {
        Allow,
        Reject,
        ReuseExisting,
    }

    public enum UIResetScope
    {
        NavigationOnly,
        Scene,
    }

    public enum UIOverlayLifetime
    {
        Persistent,
        SceneScoped,
    }

    public enum UIInputMode
    {
        Blocking,
        Passthrough,
    }

    public enum UIEntryMode
    {
        ReplaceRoot,
        PushScreen,
        ReplaceTopScreen,
        Modal,
        Overlay,
    }

    public enum UIExitPolicy
    {
        CloseSelf,
        ScreenHandled,
        OwnerHandled,
        SystemOnly,
    }

    public enum UIExitReason
    {
        Back,
        CloseButton,
        Cancel,
        Flow,
    }

    /// <summary>
    /// 单个 UI 入口的静态契约。业务层可以为同一 Screen 类型声明多个具名入口，
    /// 例如 LoadingRoot 与 LoadingReplaceTop，但每个入口的层级和重复策略不可由调用点临时改写。
    /// </summary>
    public readonly struct UIRoute<T> where T : UIScreen
    {
        public UIRoute(
            string id,
            UIEntryMode entryMode,
            UINavigationPriority priority,
            UIDuplicatePolicy duplicatePolicy,
            UIExitPolicy exitPolicy,
            bool requiresVisibleExitControl = false,
            bool exclusiveRoot = false,
            UIOverlayLifetime overlayLifetime = UIOverlayLifetime.Persistent)
        {
            Id = id?.Trim();
            EntryMode = entryMode;
            Priority = priority;
            DuplicatePolicy = duplicatePolicy;
            ExitPolicy = exitPolicy;
            RequiresVisibleExitControl = requiresVisibleExitControl;
            ExclusiveRoot = exclusiveRoot;
            OverlayLifetime = overlayLifetime;
        }

        public string Id { get; }
        public UIEntryMode EntryMode { get; }
        public UINavigationPriority Priority { get; }
        public UIDuplicatePolicy DuplicatePolicy { get; }
        public UIExitPolicy ExitPolicy { get; }
        public bool RequiresVisibleExitControl { get; }
        public bool ExclusiveRoot { get; }
        public UIOverlayLifetime OverlayLifetime { get; }
        public bool IsValid => !string.IsNullOrWhiteSpace(Id);
    }

    /// <summary>
    /// 单次打开操作的动态乐观锁；静态导航策略必须来自 <see cref="UIRoute{T}"/>。
    /// </summary>
    public readonly struct UINavigationGuard
    {
        public UINavigationGuard(long expectedSnapshotVersion, UIScreen expectedTop)
        {
            ExpectedSnapshotVersion = expectedSnapshotVersion;
            ExpectedTop = expectedTop;
        }

        public long ExpectedSnapshotVersion { get; }
        public UIScreen ExpectedTop { get; }

        public static UINavigationGuard ForScreenTop(UINavigationSnapshot snapshot, bool includeVersion = false)
        {
            if (snapshot == null)
            {
                return default;
            }

            return new UINavigationGuard(
                includeVersion ? snapshot.Version : 0L,
                snapshot.TopScreen);
        }

        public static UINavigationGuard ForModalTop(UINavigationSnapshot snapshot, bool includeVersion = false)
        {
            if (snapshot == null)
            {
                return default;
            }

            return new UINavigationGuard(
                includeVersion ? snapshot.Version : 0L,
                snapshot.TopModal);
        }
    }

    /// <summary>
    /// 单次导航请求的不可变条件。默认值等价于普通、允许重复且无快照守卫的请求。
    /// </summary>
    public readonly struct UINavigationOptions
    {
        public UINavigationOptions(
            UINavigationPriority priority,
            UIDuplicatePolicy duplicatePolicy,
            long expectedSnapshotVersion,
            UIScreen expectedTop,
            bool exclusiveRoot)
        {
            Priority = priority;
            DuplicatePolicy = duplicatePolicy;
            ExpectedSnapshotVersion = expectedSnapshotVersion;
            ExpectedTop = expectedTop;
            ExclusiveRoot = exclusiveRoot;
        }

        public UINavigationPriority Priority { get; }
        public UIDuplicatePolicy DuplicatePolicy { get; }
        public long ExpectedSnapshotVersion { get; }
        public UIScreen ExpectedTop { get; }
        public bool ExclusiveRoot { get; }
    }

    /// <summary>
    /// 可 yield 的单次事务结果。完成后结果和关联界面不会再被修改。
    /// </summary>
    public class UINavigationOperation : CustomYieldInstruction
    {
        public Guid RequestId { get; } = Guid.NewGuid();
        public UINavigationOperationState State { get; internal set; } = UINavigationOperationState.Queued;
        public UINavigationResultCode ResultCode { get; internal set; } = UINavigationResultCode.Cancelled;
        public UIScreen Screen { get; internal set; }
        public Exception Exception { get; internal set; }
        public bool IsCompleted { get; internal set; }
        public bool Succeeded => IsCompleted &&
                                 (ResultCode == UINavigationResultCode.Succeeded ||
                                  ResultCode == UINavigationResultCode.Reused);

        public override bool keepWaiting => !IsCompleted;

        internal void Complete(
            UINavigationResultCode resultCode,
            UINavigationOperationState finalState,
            UIScreen screen = null,
            Exception exception = null)
        {
            if (IsCompleted)
            {
                return;
            }

            ResultCode = resultCode;
            State = finalState;
            Screen = screen;
            Exception = exception;
            IsCompleted = true;
        }
    }

    public sealed class UINavigationOperation<T> : UINavigationOperation where T : UIScreen
    {
        public new T Screen => base.Screen as T;
    }

    /// <summary>
    /// UI 导航栈的纯只读快照。读取快照不会清理、修剪或改变任何运行时对象。
    /// </summary>
    public sealed class UINavigationSnapshot
    {
        internal UINavigationSnapshot(
            long version,
            IList<UIScreen> screens,
            IList<UIScreen> modals,
            IList<UIScreen> overlays)
        {
            Version = version;
            Screens = new ReadOnlyCollection<UIScreen>(new List<UIScreen>(screens ?? Array.Empty<UIScreen>()));
            Modals = new ReadOnlyCollection<UIScreen>(new List<UIScreen>(modals ?? Array.Empty<UIScreen>()));
            Overlays = new ReadOnlyCollection<UIScreen>(new List<UIScreen>(overlays ?? Array.Empty<UIScreen>()));
            TopScreen = Screens.Count > 0 ? Screens[Screens.Count - 1] : null;
            TopModal = Modals.Count > 0 ? Modals[Modals.Count - 1] : null;
        }

        public long Version { get; }
        public IReadOnlyList<UIScreen> Screens { get; }
        public IReadOnlyList<UIScreen> Modals { get; }
        public IReadOnlyList<UIScreen> Overlays { get; }
        public UIScreen TopScreen { get; }
        public UIScreen TopModal { get; }
    }

    /// <summary>
    /// 仅供同程序集和 friend EditMode 测试使用的实例化 seam。
    /// </summary>
    internal interface IUIScreenInstanceProvider
    {
        IUIScreenInstanceRequest BeginInstantiate(Type screenType, Transform parent);
        void Release(GameObject instance);
    }

    internal interface IUIScreenInstanceRequest
    {
        bool IsDone { get; }
        bool Succeeded { get; }
        GameObject Instance { get; }
        Exception Exception { get; }
    }
}
