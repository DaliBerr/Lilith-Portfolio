using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace Vocalith.Persistence
{
    /// <summary>
    /// 统一提供永久档槽位与全局设置的路径入口。
    /// </summary>
    public static class SavePathUtility
    {
        private const string SaveFolderName = "Saves";
        private const string ProfileFileNamePrefix = "profile-slot-";
        private const string ProfileFileNameExtension = ".json";
        private const string ProfileFileNameFormat = "profile-slot-{0}.json";
        private const string GlobalModeFileName = "global-mode.json";
        private const string ActiveRunFileNameFormat = "active-run-slot-{0}.json";
        private const string ActiveRunV2FileNameFormat = "active-run-v2-slot-{0}.json";
        private const string RetiredActiveRunFileNameFormat = "active-run-v3-slot-{0}.json";
        private const string ActiveRunV4FileNameFormat = "active-run-v4-slot-{0}.json";
        // V5 is intentionally a separate archive family.  Continuous-world saves must never
        // alias an older active-run archive because their recovery and retirement rules differ.
        private const string ActiveRunV5FileNameFormat = "active-run-v5-slot-{0}.json";
        public const int DefaultProfileSlotCount = 4;
        public const int InvalidProfileSlotIndex = -1;
        private static string developmentSaveRootOverride;

        public static bool IsUsingDevelopmentSaveRootOverride => !string.IsNullOrWhiteSpace(developmentSaveRootOverride);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            developmentSaveRootOverride = null;
        }

        /// <summary>
        /// Development Player/Editor QA 专用：在任何存档访问前，把本进程的存档根固定到隔离目录。
        /// 同一进程不允许切换到其他目录，也不提供运行中清除能力，避免自动化停止后意外写回正式存档。
        /// </summary>
        public static bool TrySetDevelopmentSaveRootOverride(string rootPath, out string error)
        {
#if !UNITY_EDITOR && !DEVELOPMENT_BUILD
            error = "Save root override is only available in Editor or Development Players.";
            return false;
#else
            if (string.IsNullOrWhiteSpace(rootPath))
            {
                error = "Save root override path is empty.";
                return false;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(rootPath);
            }
            catch (Exception exception)
            {
                error = $"Save root override path is invalid: {exception.Message}";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(developmentSaveRootOverride) &&
                !string.Equals(developmentSaveRootOverride, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                error = "Save root override is already locked for this process.";
                return false;
            }

            developmentSaveRootOverride = fullPath;
            Directory.CreateDirectory(developmentSaveRootOverride);
            error = null;
            return true;
#endif
        }

        /// <summary>
        /// summary: 返回当前项目在 persistentDataPath 下统一使用的存档目录。
        /// param: 无
        /// returns: 统一存档目录绝对路径
        /// </summary>
        public static string GetSaveDirectoryPath()
        {
            string root = string.IsNullOrWhiteSpace(developmentSaveRootOverride)
                ? Application.persistentDataPath
                : developmentSaveRootOverride;
            return Path.Combine(root, SaveFolderName);
        }

        /// <summary>
        /// summary: 返回指定栏位永久档文件的绝对路径。
        /// param name="slotIndex": 目标栏位索引，使用 0 起始的非负整数
        /// returns: 指定栏位 profile JSON 的绝对路径
        /// </summary>
        public static string GetProfileFilePath(int slotIndex)
        {
            if (!IsValidProfileSlotIndex(slotIndex))
            {
                throw new ArgumentOutOfRangeException(nameof(slotIndex), "Profile slot index must be zero or greater.");
            }

            string fileName = string.Format(CultureInfo.InvariantCulture, ProfileFileNameFormat, slotIndex + 1);
            return Path.Combine(GetSaveDirectoryPath(), fileName);
        }

        /// <summary>
        /// summary: 返回全局模式配置文件的绝对路径。
        /// param: 无
        /// returns: global-mode.json 的绝对路径
        /// </summary>
        public static string GetGlobalModeFilePath()
        {
            return Path.Combine(GetSaveDirectoryPath(), GlobalModeFileName);
        }

        /// <summary>
        /// 返回指定永久档栏位对应的独立局内档路径。局内档不参与永久 Profile DataVersion 迁移。
        /// </summary>
        public static string GetActiveRunFilePath(int slotIndex)
        {
            if (!IsValidProfileSlotIndex(slotIndex))
            {
                throw new ArgumentOutOfRangeException(nameof(slotIndex), "Profile slot index must be zero or greater.");
            }

            string fileName = string.Format(CultureInfo.InvariantCulture, ActiveRunFileNameFormat, slotIndex + 1);
            return Path.Combine(GetSaveDirectoryPath(), fileName);
        }

        /// <summary>
        /// 返回 V2 局内档路径。旧 active-run-slot 文件只供一次性废弃检测，不参与 V2 恢复。
        /// </summary>
        public static string GetActiveRunV2FilePath(int slotIndex)
        {
            if (!IsValidProfileSlotIndex(slotIndex))
            {
                throw new ArgumentOutOfRangeException(nameof(slotIndex), "Profile slot index must be zero or greater.");
            }

            string fileName = string.Format(CultureInfo.InvariantCulture, ActiveRunV2FileNameFormat, slotIndex + 1);
            return Path.Combine(GetSaveDirectoryPath(), fileName);
        }

        /// <summary>
        /// 返回当前 V4 局内档路径。局内档不做跨版本迁移。
        /// </summary>
        public static string GetActiveRunV4FilePath(int slotIndex)
        {
            if (!IsValidProfileSlotIndex(slotIndex))
            {
                throw new ArgumentOutOfRangeException(nameof(slotIndex), "Profile slot index must be zero or greater.");
            }

            string fileName = string.Format(CultureInfo.InvariantCulture, ActiveRunV4FileNameFormat, slotIndex + 1);
            return Path.Combine(GetSaveDirectoryPath(), fileName);
        }

        /// <summary>
        /// 返回连续世界 V5 局内档路径。该文件与 V4 及其备份链完全隔离，调用方必须先完成
        /// V5 的严格版本分派，不能把它当作旧档的自动迁移目标。
        /// </summary>
        public static string GetActiveRunV5FilePath(int slotIndex)
        {
            if (!IsValidProfileSlotIndex(slotIndex))
            {
                throw new ArgumentOutOfRangeException(nameof(slotIndex), "Profile slot index must be zero or greater.");
            }

            string fileName = string.Format(CultureInfo.InvariantCulture, ActiveRunV5FileNameFormat, slotIndex + 1);
            return Path.Combine(GetSaveDirectoryPath(), "WorldV2", fileName);
        }

        public static string GetPreviousActiveRunV5FilePath(int slotIndex)
        {
            if (!IsValidProfileSlotIndex(slotIndex))
            {
                throw new ArgumentOutOfRangeException(nameof(slotIndex), "Profile slot index must be zero or greater.");
            }

            string fileName = string.Format(CultureInfo.InvariantCulture, ActiveRunV5FileNameFormat, slotIndex + 1);
            return Path.Combine(GetSaveDirectoryPath(), fileName);
        }

        /// <summary>
        /// 返回所有只会被当前局内档仓库删除的废弃路径；调用方不得读取或迁移其内容。
        /// </summary>
        public static IReadOnlyList<string> GetRetiredActiveRunFilePaths(int slotIndex)
        {
            if (!IsValidProfileSlotIndex(slotIndex))
            {
                throw new ArgumentOutOfRangeException(nameof(slotIndex), "Profile slot index must be zero or greater.");
            }

            int oneBasedSlot = slotIndex + 1;
            string saveDirectory = GetSaveDirectoryPath();
            return new[]
            {
                Path.Combine(saveDirectory, string.Format(CultureInfo.InvariantCulture, ActiveRunFileNameFormat, oneBasedSlot)),
                Path.Combine(saveDirectory, string.Format(CultureInfo.InvariantCulture, ActiveRunV2FileNameFormat, oneBasedSlot)),
                Path.Combine(saveDirectory, string.Format(CultureInfo.InvariantCulture, RetiredActiveRunFileNameFormat, oneBasedSlot)),
            };
        }

        /// <summary>
        /// summary: 判断给定栏位索引是否为有效的非负槽位索引。
        /// param name="slotIndex": 目标栏位索引
        /// returns: 栏位索引有效时返回 true
        /// </summary>
        public static bool IsValidProfileSlotIndex(int slotIndex)
        {
            return slotIndex >= 0;
        }

        /// <summary>
        /// summary: 尝试从 profile-slot-N.json 文件名反解析 0 起始槽位索引。
        /// param name="fileName": 文件名或完整路径
        /// param name="slotIndex": 成功时输出 0 起始槽位索引
        /// returns: 文件名符合永久档槽位命名时返回 true
        /// </summary>
        public static bool TryParseProfileSlotIndex(string fileName, out int slotIndex)
        {
            slotIndex = InvalidProfileSlotIndex;
            string normalizedFileName = Path.GetFileName(fileName);
            if (string.IsNullOrWhiteSpace(normalizedFileName)
                || !normalizedFileName.StartsWith(ProfileFileNamePrefix, StringComparison.OrdinalIgnoreCase)
                || !normalizedFileName.EndsWith(ProfileFileNameExtension, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            int numberStart = ProfileFileNamePrefix.Length;
            int numberLength = normalizedFileName.Length - numberStart - ProfileFileNameExtension.Length;
            if (numberLength <= 0)
            {
                return false;
            }

            string numberText = normalizedFileName.Substring(numberStart, numberLength);
            if (!int.TryParse(numberText, NumberStyles.None, CultureInfo.InvariantCulture, out int oneBasedSlotNumber)
                || oneBasedSlotNumber <= 0)
            {
                return false;
            }

            slotIndex = oneBasedSlotNumber - 1;
            return true;
        }

        /// <summary>
        /// summary: 枚举当前磁盘上所有合法永久档槽位索引，并按索引升序返回。
        /// param: 无
        /// returns: 当前存在 profile JSON 的 0 起始槽位索引列表
        /// </summary>
        public static int[] EnumerateExistingProfileSlotIndices()
        {
            string saveDirectoryPath = GetSaveDirectoryPath();
            if (!Directory.Exists(saveDirectoryPath))
            {
                return Array.Empty<int>();
            }

            SortedSet<int> slotIndices = new();
            foreach (string filePath in Directory.EnumerateFiles(saveDirectoryPath, $"{ProfileFileNamePrefix}*{ProfileFileNameExtension}", SearchOption.TopDirectoryOnly))
            {
                if (TryParseProfileSlotIndex(filePath, out int slotIndex))
                {
                    slotIndices.Add(slotIndex);
                }
            }

            int[] results = new int[slotIndices.Count];
            slotIndices.CopyTo(results);
            return results;
        }

        /// <summary>
        /// summary: 从 0 开始查找当前磁盘上第一个没有 profile JSON 的槽位索引。
        /// param: 无
        /// returns: 当前最小空槽位索引
        /// </summary>
        public static int FindNextEmptyProfileSlotIndex()
        {
            HashSet<int> existingSlotIndices = new(EnumerateExistingProfileSlotIndices());
            for (int slotIndex = 0; slotIndex < int.MaxValue; slotIndex++)
            {
                if (!existingSlotIndices.Contains(slotIndex))
                {
                    return slotIndex;
                }
            }

            throw new InvalidOperationException("No available profile slot index remains.");
        }

        /// <summary>
        /// summary: 确保持久化目录存在，不存在时自动创建。
        /// param: 无
        /// returns: 无
        /// </summary>
        public static void EnsureSaveDirectoryExists()
        {
            string saveDirectoryPath = GetSaveDirectoryPath();
            if (!Directory.Exists(saveDirectoryPath))
            {
                Directory.CreateDirectory(saveDirectoryPath);
            }
        }
    }
}
