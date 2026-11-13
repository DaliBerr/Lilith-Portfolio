using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace Vocalith.Audio
{
    /// <summary>Shares pending and completed loads; owners release the exact entry they retained.</summary>
    internal sealed class AudioAddressClipCache
    {
        internal sealed class Entry
        {
            internal readonly string Address;
            internal readonly AddressableAssetLease<AudioClip> Lease;
            internal int RetainCount = 1;
            internal AsyncOperationHandle<AudioClip> Handle => Lease.Handle;
            internal AudioClip Clip => !Lease.IsDisposed && Handle.IsValid() && Handle.IsDone &&
                Handle.Status == AsyncOperationStatus.Succeeded ? Handle.Result : null;

            internal Entry(string address, AsyncOperationHandle<AudioClip> handle)
            {
                Address = address;
                Lease = new AddressableAssetLease<AudioClip>(handle);
            }
        }

        private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
        private readonly Func<string, AsyncOperationHandle<AudioClip>> load;

        internal AudioAddressClipCache(Func<string, AsyncOperationHandle<AudioClip>> load = null)
            => this.load = load ?? (address => Addressables.LoadAssetAsync<AudioClip>(address));

        internal Entry Retain(string address)
        {
            if (entries.TryGetValue(address, out Entry entry))
            {
                entry.RetainCount++;
                return entry;
            }

            entry = new Entry(address, load(address));
            entries.Add(address, entry);
            return entry;
        }

        internal bool TryGetClip(string address, out AudioClip clip)
        {
            clip = entries.TryGetValue(address, out Entry entry) ? entry.Clip : null;
            return clip != null;
        }

        internal void Release(Entry entry)
        {
            if (entry == null || entry.RetainCount <= 0 || --entry.RetainCount > 0) return;
            Remove(entry);
        }

        internal void RemoveFailed(Entry entry) => Remove(entry);

        private void Remove(Entry entry)
        {
            if (entries.TryGetValue(entry.Address, out Entry current) && ReferenceEquals(entry, current))
                entries.Remove(entry.Address);
            entry.Lease.Dispose();
        }

        internal void Clear()
        {
            foreach (Entry entry in entries.Values) entry.Lease.Dispose();
            entries.Clear();
        }
    }
}
