using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using UnityEngine;

namespace Vocalith.Persistence
{
    public enum PersistentJsonLoadStatus
    {
        Missing = 0,
        LoadedPrimary = 1,
        LoadedBackup = 2,
        Failed = 3,
    }

    public readonly struct PersistentJsonLoadResult<T> where T : class
    {
        public PersistentJsonLoadResult(
            PersistentJsonLoadStatus status,
            string filePath,
            T value,
            string backupPath,
            string quarantinedPath,
            Exception exception)
        {
            Status = status;
            FilePath = filePath;
            Value = value;
            BackupPath = backupPath;
            QuarantinedPath = quarantinedPath;
            Exception = exception;
        }

        public PersistentJsonLoadStatus Status { get; }
        public string FilePath { get; }
        public T Value { get; }
        public string BackupPath { get; }
        public string QuarantinedPath { get; }
        public Exception Exception { get; }
        public bool Success => Status == PersistentJsonLoadStatus.LoadedPrimary || Status == PersistentJsonLoadStatus.LoadedBackup;
        public bool LoadedFromBackup => Status == PersistentJsonLoadStatus.LoadedBackup;
    }

    public readonly struct PersistentJsonSaveResult
    {
        public PersistentJsonSaveResult(
            bool success,
            string filePath,
            string tempPath,
            string backupPath,
            Exception exception)
            : this(success, filePath, tempPath, backupPath, exception, default)
        {
        }

        public PersistentJsonSaveResult(
            bool success, string filePath, string tempPath, string backupPath, Exception exception, ReadOnlyMemory<byte> encodedJson)
        {
            Success = success;
            FilePath = filePath;
            TempPath = tempPath;
            BackupPath = backupPath;
            Exception = exception;
            EncodedJson = encodedJson;
        }

        public bool Success { get; }
        public string FilePath { get; }
        public string TempPath { get; }
        public string BackupPath { get; }
        public Exception Exception { get; }
        /// <summary>The bytes committed by a successful strict write, including the encoding preamble.</summary>
        public ReadOnlyMemory<byte> EncodedJson { get; }
    }

    public static class PersistentJsonFileStore
    {
        private const string TempExtension = ".tmp";
        private const string BackupExtension = ".bak";
        private const string CorruptSuffix = ".corrupt-";
        private static int runtimeMainThreadId;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void CaptureRuntimeThread() => runtimeMainThreadId = Thread.CurrentThread.ManagedThreadId;

        private static bool IsRuntimeMainThread => runtimeMainThreadId != 0 &&
            Thread.CurrentThread.ManagedThreadId == runtimeMainThreadId && Application.isPlaying;

        private static void RequireBackgroundWrite()
        {
            if (IsRuntimeMainThread)
                throw new InvalidOperationException("Runtime persistence must be scheduled on a background writer and awaited by its owner.");
        }

        public static PersistentJsonLoadResult<T> LoadWithBackupRecovery<T>(
            string filePath,
            JsonSerializerSettings serializerSettings,
            Encoding encoding = null,
            bool repairPrimary = true) where T : class
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return new PersistentJsonLoadResult<T>(
                    PersistentJsonLoadStatus.Failed,
                    filePath,
                    null,
                    null,
                    null,
                    new ArgumentException("A persistent JSON file path is required.", nameof(filePath)));
            }

            string backupPath = BuildBackupPath(filePath);
            encoding ??= Encoding.UTF8;

            if (!File.Exists(filePath))
            {
                return new PersistentJsonLoadResult<T>(
                    PersistentJsonLoadStatus.Missing,
                    filePath,
                    null,
                    backupPath,
                    null,
                    null);
            }

            if (TryReadJson(filePath, serializerSettings, encoding, out T primaryValue, out Exception primaryException))
            {
                return new PersistentJsonLoadResult<T>(
                    PersistentJsonLoadStatus.LoadedPrimary,
                    filePath,
                    primaryValue,
                    backupPath,
                    null,
                    null);
            }

            if (File.Exists(backupPath)
                && TryReadJson(backupPath, serializerSettings, encoding, out T backupValue, out Exception backupException))
            {
                if (!repairPrimary)
                    return new PersistentJsonLoadResult<T>(PersistentJsonLoadStatus.LoadedBackup,
                        filePath, backupValue, backupPath, null, primaryException);
                string quarantinedPath = TryQuarantineCorruptFile(filePath);
                PersistentJsonSaveResult restoreResult = SaveAtomic(filePath, backupValue, serializerSettings, encoding);
                return new PersistentJsonLoadResult<T>(
                    PersistentJsonLoadStatus.LoadedBackup,
                    filePath,
                    backupValue,
                    backupPath,
                    quarantinedPath,
                    restoreResult.Success ? primaryException : restoreResult.Exception ?? primaryException);
            }

            Exception failureException = primaryException;
            if (File.Exists(backupPath)
                && TryReadJson<T>(backupPath, serializerSettings, encoding, out T _, out Exception failedBackupException) == false)
            {
                failureException = failedBackupException ?? primaryException;
            }

            string failedQuarantinedPath = repairPrimary ? TryQuarantineCorruptFile(filePath) : null;
            return new PersistentJsonLoadResult<T>(
                PersistentJsonLoadStatus.Failed,
                filePath,
                null,
                backupPath,
                failedQuarantinedPath,
                failureException);
        }

        public static PersistentJsonSaveResult SaveAtomic<T>(
            string filePath,
            T value,
            JsonSerializerSettings serializerSettings,
            Encoding encoding = null) where T : class
        {
            string tempPath = BuildTempPath(filePath);
            string backupPath = BuildBackupPath(filePath);
            try
            {
                RequireBackgroundWrite();
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    throw new ArgumentException("A persistent JSON file path is required.", nameof(filePath));
                }

                string directoryPath = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(directoryPath) && !Directory.Exists(directoryPath))
                {
                    Directory.CreateDirectory(directoryPath);
                }

                encoding ??= Encoding.UTF8;
                string json = JsonConvert.SerializeObject(value, serializerSettings);
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }

                File.WriteAllText(tempPath, json, encoding);
                CommitTempFile(tempPath, filePath, backupPath);
                return new PersistentJsonSaveResult(true, filePath, tempPath, backupPath, null);
            }
            catch (Exception exception)
            {
                TryDeleteTempFile(tempPath);
                return new PersistentJsonSaveResult(false, filePath, tempPath, backupPath, exception);
            }
        }

        /// <summary>
        /// Writes a complete JSON value through the same temporary-file chain as <see cref="SaveAtomic{T}"/>,
        /// but never degrades a failed replacement into copy-overwrite semantics.
        ///
        /// This is intended for formats whose caller commits game state only after the filesystem replacement
        /// succeeds.  When a primary file already exists, a failed <see cref="File.Replace(string,string,string,bool)"/>
        /// leaves the existing primary and backup as the recovery authority and this method returns failure.
        /// </summary>
        public static PersistentJsonSaveResult SaveAtomicStrict<T>(
            string filePath,
            T value,
            JsonSerializerSettings serializerSettings,
            Encoding encoding = null) where T : class
        {
            string tempPath = BuildTempPath(filePath);
            string backupPath = BuildBackupPath(filePath);
            try
            {
                RequireBackgroundWrite();
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    throw new ArgumentException("A persistent JSON file path is required.", nameof(filePath));
                }

                string directoryPath = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(directoryPath) && !Directory.Exists(directoryPath))
                {
                    Directory.CreateDirectory(directoryPath);
                }

                encoding ??= Encoding.UTF8;
                // Serialize directly to encoded bytes. Avoid building a second full-size UTF-16 JSON
                // string, then scanning it twice again for byte count and encoding.
                int capacity = File.Exists(filePath) ? checked((int)new FileInfo(filePath).Length + 16384) : 16384;
                byte[] encodedJson;
                using (var buffer = new MemoryStream(capacity))
                {
                    using (var textWriter = new StreamWriter(buffer, encoding, 16384, leaveOpen: true))
                    using (var jsonWriter = new JsonTextWriter(textWriter) { CloseOutput = false })
                        JsonSerializer.CreateDefault(serializerSettings).Serialize(jsonWriter, value);
                    encodedJson = buffer.ToArray();
                }
                if (File.Exists(tempPath)) File.Delete(tempPath);
                File.WriteAllBytes(tempPath, encodedJson);
                CommitTempFileStrict(tempPath, filePath, backupPath);
                return new PersistentJsonSaveResult(true, filePath, tempPath, backupPath, null, encodedJson);
            }
            catch (Exception exception)
            {
                TryDeleteTempFile(tempPath);
                return new PersistentJsonSaveResult(false, filePath, tempPath, backupPath, exception);
            }
        }

        public static PersistentJsonSaveResult DeleteIfExists(string filePath)
        {
            try
            {
                RequireBackgroundWrite();
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }

                return new PersistentJsonSaveResult(true, filePath, null, BuildBackupPath(filePath), null);
            }
            catch (Exception exception)
            {
                return new PersistentJsonSaveResult(false, filePath, null, BuildBackupPath(filePath), exception);
            }
        }

        public static bool Exists(string filePath)
        {
            return File.Exists(filePath);
        }

        public static long GetLastWriteUtcTicks(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return 0L;
            }

            DateTime lastWriteUtc = File.GetLastWriteTimeUtc(filePath);
            return lastWriteUtc == default ? 0L : lastWriteUtc.Ticks;
        }

        public static long GetLastWriteUtcTicks(string filePath, long fallbackTicks)
        {
            return fallbackTicks > 0L ? fallbackTicks : GetLastWriteUtcTicks(filePath);
        }

        private static bool TryReadJson<T>(
            string filePath,
            JsonSerializerSettings serializerSettings,
            Encoding encoding,
            out T value,
            out Exception exception) where T : class
        {
            value = null;
            exception = null;
            try
            {
                string json = File.ReadAllText(filePath, encoding);
                value = JsonConvert.DeserializeObject<T>(json, serializerSettings);
                return true;
            }
            catch (Exception readException)
            {
                exception = readException;
                return false;
            }
        }

        private static void CommitTempFile(string tempPath, string filePath, string backupPath)
        {
            // File.Replace gives the happy path an atomic commit while producing the backup from the old primary.
            if (File.Exists(filePath))
            {
                try
                {
                    if (File.Exists(backupPath))
                    {
                        File.Delete(backupPath);
                    }

                    File.Replace(tempPath, filePath, backupPath, ignoreMetadataErrors: true);
                    return;
                }
                catch (PlatformNotSupportedException)
                {
                    CopyTempOverPrimary(tempPath, filePath, backupPath);
                    return;
                }
                catch (UnauthorizedAccessException)
                {
                    throw;
                }
                catch (IOException)
                {
                    CopyTempOverPrimary(tempPath, filePath, backupPath);
                    return;
                }
            }

            File.Move(tempPath, filePath);
        }

        private static void CommitTempFileStrict(string tempPath, string filePath, string backupPath)
        {
            if (!File.Exists(filePath))
            {
                File.Move(tempPath, filePath);
                return;
            }

            try
            {
                // Do not pre-delete an existing backup.  File.Replace owns replacing that backup as part of
                // the filesystem operation; if it cannot do so, the old primary/backup pair must remain intact.
                File.Replace(tempPath, filePath, backupPath, ignoreMetadataErrors: true);
            }
            catch (Exception exception) when (
                exception is PlatformNotSupportedException ||
                exception is IOException ||
                exception is UnauthorizedAccessException)
            {
                throw new IOException(
                    "Strict atomic JSON commit could not replace the existing primary file; the candidate was not committed.",
                    exception);
            }
        }

        private static void CopyTempOverPrimary(string tempPath, string filePath, string backupPath)
        {
            if (File.Exists(filePath))
            {
                File.Copy(filePath, backupPath, overwrite: true);
            }

            File.Copy(tempPath, filePath, overwrite: true);
            File.Delete(tempPath);
        }

        private static string TryQuarantineCorruptFile(string filePath)
        {
            if (IsRuntimeMainThread) return null;
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return null;
            }

            for (int attempt = 0; attempt < 100; attempt++)
            {
                string suffix = DateTime.UtcNow.ToString("yyyyMMddHHmmssfffffff", CultureInfo.InvariantCulture);
                string candidatePath = attempt == 0
                    ? filePath + CorruptSuffix + suffix
                    : filePath + CorruptSuffix + suffix + "-" + attempt.ToString(CultureInfo.InvariantCulture);
                if (File.Exists(candidatePath))
                {
                    continue;
                }

                try
                {
                    File.Move(filePath, candidatePath);
                    return candidatePath;
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                    return null;
                }
            }

            return null;
        }

        private static void TryDeleteTempFile(string tempPath)
        {
            if (IsRuntimeMainThread) return;
            try
            {
                if (!string.IsNullOrWhiteSpace(tempPath) && File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private static string BuildTempPath(string filePath)
        {
            return string.IsNullOrWhiteSpace(filePath) ? null : filePath + TempExtension;
        }

        private static string BuildBackupPath(string filePath)
        {
            return string.IsNullOrWhiteSpace(filePath) ? null : filePath + BackupExtension;
        }
    }
}
