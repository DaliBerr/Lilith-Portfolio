using System;
using System.Collections;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace Vocalith
{
    /// <summary>Owns one load reference, including while its asynchronous operation is pending.</summary>
    public sealed class AddressableAssetLease<T> : IDisposable
    {
        public AsyncOperationHandle<T> Handle { get; }
        public bool IsDisposed { get; private set; }

        public AddressableAssetLease(string address) : this(Addressables.LoadAssetAsync<T>(address)) { }

        internal AddressableAssetLease(AsyncOperationHandle<T> handle) => Handle = handle;

        public IEnumerator WaitUntilDone()
        {
            while (!IsDisposed && Handle.IsValid() && !Handle.IsDone) yield return null;
        }

        public void Dispose()
        {
            if (IsDisposed) return;
            IsDisposed = true;
            if (Handle.IsValid()) Addressables.Release(Handle);
        }
    }
}
