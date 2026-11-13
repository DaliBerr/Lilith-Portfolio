using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEngine;
using Vocalith.Persistence;

public sealed class PersistentJsonFileStoreTests
{
    private static readonly JsonSerializerSettings SerializerSettings = new()
    {
        Formatting = Formatting.Indented
    };

    private string testDirectoryPath;

    [SetUp]
    public void SetUp()
    {
        testDirectoryPath = Path.Combine(Application.temporaryCachePath, "PersistentJsonFileStoreTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDirectoryPath);
    }

    [TearDown]
    public void TearDown()
    {
        if (!string.IsNullOrEmpty(testDirectoryPath) && Directory.Exists(testDirectoryPath))
        {
            Directory.Delete(testDirectoryPath, recursive: true);
        }
    }

    [Test]
    public void SaveAtomic_FirstWrite_CreatesPrimaryWithoutBackup()
    {
        string filePath = BuildPath("profile.json");

        PersistentJsonSaveResult saveResult = PersistentJsonFileStore.SaveAtomic(
            filePath,
            new StoreTestData { Value = 7, Name = "first" },
            SerializerSettings,
            Encoding.UTF8);

        Assert.That(saveResult.Success, Is.True);
        Assert.That(File.Exists(filePath), Is.True);
        Assert.That(File.Exists(filePath + ".bak"), Is.False);
        Assert.That(File.Exists(filePath + ".tmp"), Is.False);
        Assert.That(ReadData(filePath).Value, Is.EqualTo(7));
    }

    [Test]
    public void SaveAtomic_SecondWrite_CreatesBackupFromPreviousPrimary()
    {
        string filePath = BuildPath("profile.json");

        Assert.That(PersistentJsonFileStore.SaveAtomic(
            filePath,
            new StoreTestData { Value = 1, Name = "old" },
            SerializerSettings,
            Encoding.UTF8).Success, Is.True);
        Assert.That(PersistentJsonFileStore.SaveAtomic(
            filePath,
            new StoreTestData { Value = 2, Name = "new" },
            SerializerSettings,
            Encoding.UTF8).Success, Is.True);

        Assert.That(ReadData(filePath).Value, Is.EqualTo(2));
        Assert.That(ReadData(filePath + ".bak").Value, Is.EqualTo(1));
        Assert.That(File.Exists(filePath + ".tmp"), Is.False);
    }

    [Test]
    public void LoadWithBackupRecovery_CorruptPrimary_RestoresBackupAndQuarantinesPrimary()
    {
        string filePath = BuildPath("profile.json");
        Assert.That(PersistentJsonFileStore.SaveAtomic(
            filePath,
            new StoreTestData { Value = 1, Name = "old" },
            SerializerSettings,
            Encoding.UTF8).Success, Is.True);
        Assert.That(PersistentJsonFileStore.SaveAtomic(
            filePath,
            new StoreTestData { Value = 2, Name = "new" },
            SerializerSettings,
            Encoding.UTF8).Success, Is.True);
        File.WriteAllText(filePath, "{ broken json", Encoding.UTF8);

        PersistentJsonLoadResult<StoreTestData> loadResult =
            PersistentJsonFileStore.LoadWithBackupRecovery<StoreTestData>(filePath, SerializerSettings, Encoding.UTF8);

        Assert.That(loadResult.Success, Is.True);
        Assert.That(loadResult.LoadedFromBackup, Is.True);
        Assert.That(loadResult.Value.Value, Is.EqualTo(1));
        Assert.That(File.Exists(loadResult.QuarantinedPath), Is.True);
        Assert.That(ReadData(filePath).Value, Is.EqualTo(1));
        Assert.That(File.Exists(filePath + ".tmp"), Is.False);
    }

    [Test]
    public void LoadWithBackupRecovery_CorruptPrimaryWithoutBackup_ReturnsFailedAndQuarantinesPrimary()
    {
        string filePath = BuildPath("profile.json");
        File.WriteAllText(filePath, "{ broken json", Encoding.UTF8);

        PersistentJsonLoadResult<StoreTestData> loadResult =
            PersistentJsonFileStore.LoadWithBackupRecovery<StoreTestData>(filePath, SerializerSettings, Encoding.UTF8);

        Assert.That(loadResult.Success, Is.False);
        Assert.That(loadResult.Status, Is.EqualTo(PersistentJsonLoadStatus.Failed));
        Assert.That(File.Exists(filePath), Is.False);
        Assert.That(File.Exists(loadResult.QuarantinedPath), Is.True);
        Assert.That(loadResult.Exception, Is.Not.Null);
    }

    [Test]
    public void DeleteIfExists_RemovesOnlyPrimary()
    {
        string filePath = BuildPath("profile.json");
        string backupPath = filePath + ".bak";
        string corruptPath = filePath + ".corrupt-test";
        File.WriteAllText(filePath, "primary", Encoding.UTF8);
        File.WriteAllText(backupPath, "backup", Encoding.UTF8);
        File.WriteAllText(corruptPath, "corrupt", Encoding.UTF8);

        PersistentJsonSaveResult deleteResult = PersistentJsonFileStore.DeleteIfExists(filePath);

        Assert.That(deleteResult.Success, Is.True);
        Assert.That(File.Exists(filePath), Is.False);
        Assert.That(File.Exists(backupPath), Is.True);
        Assert.That(File.Exists(corruptPath), Is.True);
    }

    private string BuildPath(string fileName)
    {
        return Path.Combine(testDirectoryPath, fileName);
    }

    private static StoreTestData ReadData(string filePath)
    {
        string json = File.ReadAllText(filePath, Encoding.UTF8);
        return JsonConvert.DeserializeObject<StoreTestData>(json, SerializerSettings);
    }

    private sealed class StoreTestData
    {
        public int Value;
        public string Name;
    }
}
