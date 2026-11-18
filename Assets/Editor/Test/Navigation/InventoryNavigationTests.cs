using System;
using NUnit.Framework;
using UnityEngine;
using Vocalith.UI;

namespace Portfolio.Navigation
{
    public sealed class InventoryNavigationTests
    {
        private EditModeNavigationHost host;
        private UIManager ui;

        [SetUp]
        public void SetUp()
        {
            host = new EditModeNavigationHost();
            ui = host.Manager;
        }

        [TearDown]
        public void TearDown() => host.Dispose();

        [Test]
        public void OpenInventoryTwice_ReusesTopPage()
        {
            var first = InventoryNavigationExample.OpenInventory(ui);
            host.RunQueue();
            Assert.That(first.ResultCode, Is.EqualTo(UINavigationResultCode.Succeeded));

            var second = InventoryNavigationExample.OpenInventory(ui);
            host.RunQueue();
            Assert.That(second.ResultCode, Is.EqualTo(UINavigationResultCode.Reused));
            Assert.That(second.Screen, Is.SameAs(first.Screen));
            Assert.That(ui.Snapshot.Screens, Has.Count.EqualTo(1));
            Assert.That(host.InstanceCount, Is.EqualTo(1));
        }

        [Test]
        public void DoubleClickItem_OpensOneModal_AndCloseReturnsToInventory()
        {
            var inventory = InventoryNavigationExample.OpenInventory(ui);
            host.RunQueue();
            var first = InventoryNavigationExample.OpenItemDetails(ui, "火球词元");
            var duplicate = InventoryNavigationExample.OpenItemDetails(ui, "火球词元");

            Assert.That(duplicate.ResultCode, Is.EqualTo(UINavigationResultCode.RejectedDuplicate));
            host.RunQueue();
            Assert.That(first.ResultCode, Is.EqualTo(UINavigationResultCode.Succeeded));
            Assert.That(first.Screen.ItemName, Is.EqualTo("火球词元"));
            Assert.That(ui.Snapshot.TopModal, Is.SameAs(first.Screen));
            Assert.That(ui.Snapshot.Modals, Has.Count.EqualTo(1));
            Assert.That(host.InstanceCount, Is.EqualTo(2));

            var close = ui.Close(first.Screen);
            host.RunQueue();
            Assert.That(close.ResultCode, Is.EqualTo(UINavigationResultCode.Succeeded));
            Assert.That(ui.Snapshot.Modals, Is.Empty);
            Assert.That(ui.Snapshot.TopScreen, Is.SameAs(inventory.Screen));
        }

        [Test]
        public void PrepareDetailsFails_LeavesInventoryUsableAndReleasesStagedModal()
        {
            var inventory = InventoryNavigationExample.OpenInventory(ui);
            host.RunQueue();
            var before = ui.Snapshot;
            Assert.That(inventory.ResultCode, Is.EqualTo(UINavigationResultCode.Succeeded));

            var failed = InventoryNavigationExample.OpenItemDetails(ui, null);
            host.RunQueue();

            Assert.That(failed.ResultCode, Is.EqualTo(UINavigationResultCode.PrepareFailed));
            Assert.That(failed.Exception, Is.TypeOf<InvalidOperationException>());
            Assert.That(ui.Snapshot.Version, Is.EqualTo(before.Version));
            Assert.That(ui.Snapshot.TopScreen, Is.SameAs(inventory.Screen));
            Assert.That(ui.Snapshot.Modals, Is.Empty);
            Assert.That(inventory.Screen.GetComponent<CanvasGroup>().interactable, Is.True);
            Assert.That(host.ReleasedPageTypes, Is.EqualTo(new[] { typeof(ItemDetailsScreen) }));

            var retry = InventoryNavigationExample.OpenItemDetails(ui, "追踪冰弹");
            host.RunQueue();
            Assert.That(retry.ResultCode, Is.EqualTo(UINavigationResultCode.Succeeded));
            Assert.That(ui.Snapshot.TopModal, Is.SameAs(retry.Screen));
        }
    }
}
