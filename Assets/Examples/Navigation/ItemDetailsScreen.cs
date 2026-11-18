using System;
using System.Collections;
using Vocalith.UI;

namespace Portfolio.Navigation
{
    public sealed class ItemDetailsScreen : UIScreen
    {
        public string ItemName { get; set; }

        protected override IEnumerator OnPrepareForShow()
        {
            if (string.IsNullOrWhiteSpace(ItemName))
                throw new InvalidOperationException("缺少要显示的道具名称。");

            yield break;
        }
    }
}
