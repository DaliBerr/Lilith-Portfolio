using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using Vocalith.UI;
using Object = UnityEngine.Object;

namespace Portfolio.Navigation
{
    // 提供临时页面及零时长转场。排队、去重、准备、提交和释放均由真实 UIManager 执行。
    internal sealed class EditModeNavigationHost : IUIScreenInstanceProvider, IDisposable
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly GameObject root = new("Navigation example", typeof(RectTransform), typeof(Canvas));
        private readonly List<Type> releasedPageTypes = new();

        public UIManager Manager { get; }
        public int InstanceCount { get; private set; }
        public IReadOnlyList<Type> ReleasedPageTypes => releasedPageTypes;

        public EditModeNavigationHost()
        {
            Manager = root.AddComponent<UIManager>();
            Manager.rootCanvas = root.GetComponent<Canvas>();
            Manager.layerScreen = AddLayer("Screens");
            Manager.layerModal = AddLayer("Modals");
            Manager.defaultShow = Manager.defaultHide = 0f;

            var staging = AddLayer("Staging");
            SetField("stagingLayer", staging);
            SetField("stagingCanvasGroup", staging.gameObject.AddComponent<CanvasGroup>());
            SetField("navigationInputShield", AddLayer("Input shield").gameObject.AddComponent<CanvasGroup>());
            SetField("instanceProvider", this);
            // EditMode 由测试推进队列，无须进入 PlayMode 或调用 MonoBehaviour.StartCoroutine。
            SetField("queueRunning", true);
        }

        private RectTransform AddLayer(string name)
        {
            var layer = new GameObject(name, typeof(RectTransform));
            layer.transform.SetParent(root.transform, false);
            return (RectTransform)layer.transform;
        }

        private void SetField(string name, object value)
        {
            typeof(UIManager).GetField(name, PrivateInstance).SetValue(Manager, value);
        }

        public void RunQueue()
        {
            var process = typeof(UIManager).GetMethod("ProcessQueue", PrivateInstance);
            var stack = new Stack<IEnumerator>();
            stack.Push((IEnumerator)process.Invoke(Manager, null));
            try
            {
                for (int step = 0; stack.Count > 0; step++)
                {
                    Assert.That(step, Is.LessThan(1000), "无动画、同步实例化的导航队列应当能排空。");
                    var frame = stack.Peek();
                    if (!frame.MoveNext())
                        (stack.Pop() as IDisposable)?.Dispose();
                    else if (frame.Current is IEnumerator nested)
                        stack.Push(nested);
                }
            }
            finally
            {
                while (stack.Count > 0)
                    (stack.Pop() as IDisposable)?.Dispose();
                SetField("queueRunning", true);
            }
        }

        public IUIScreenInstanceRequest BeginInstantiate(Type screenType, Transform parent)
        {
            InstanceCount++;
            var page = new GameObject(screenType.Name, typeof(RectTransform), typeof(CanvasGroup), screenType);
            page.transform.SetParent(parent, false);
            return new ReadyPage(page);
        }

        public void Release(GameObject instance)
        {
            releasedPageTypes.Add(instance.GetComponent<UIScreen>().GetType());
            Object.DestroyImmediate(instance);
        }

        public void Dispose() => Object.DestroyImmediate(root);

        private sealed class ReadyPage : IUIScreenInstanceRequest
        {
            public ReadyPage(GameObject instance) => Instance = instance;
            public GameObject Instance { get; }
            public bool IsDone => true;
            public bool Succeeded => true;
            public Exception Exception => null;
        }
    }
}
