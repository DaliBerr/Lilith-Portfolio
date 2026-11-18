using Vocalith.UI;

namespace Portfolio.Navigation
{
    // 示例采用游戏里相同的具名路由入口。业务调用点只传本次打开所需的数据。
    public static class InventoryNavigationExample
    {
        private static readonly UIRoute<InventoryScreen> Inventory = new(
            "inventory", UIEntryMode.PushScreen, UINavigationPriority.Normal,
            UIDuplicatePolicy.ReuseExisting, UIExitPolicy.CloseSelf);

        private static readonly UIRoute<ItemDetailsScreen> Details = new(
            "inventory.item-details", UIEntryMode.Modal, UINavigationPriority.Normal,
            UIDuplicatePolicy.Reject, UIExitPolicy.CloseSelf);

        public static UINavigationOperation<InventoryScreen> OpenInventory(UIManager ui)
        {
            return ui.Open(Inventory);
        }

        public static UINavigationOperation<ItemDetailsScreen> OpenItemDetails(UIManager ui, string itemName)
        {
            return ui.Open(Details, page => page.ItemName = itemName);
        }
    }
}
