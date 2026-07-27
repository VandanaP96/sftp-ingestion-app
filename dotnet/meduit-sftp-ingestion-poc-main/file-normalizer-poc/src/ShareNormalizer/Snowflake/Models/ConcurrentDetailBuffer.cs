using System.Collections.Concurrent;
using System.Collections.Generic;

namespace Meduit.ShareNormalizer.Snowflake.Models
{
    internal sealed class ConcurrentDetailBuffer
    {
        private readonly ConcurrentQueue<InventoryWorkItem> _queue =
            new ConcurrentQueue<InventoryWorkItem>();

        public int Count
        {
            get
            {
                return _queue.Count;
            }
        }

        public void Add(
            InventoryWorkItem item)
        {
            _queue.Enqueue(item);
        }

        public List<InventoryWorkItem> Drain()
        {
            List<InventoryWorkItem> list =
                new List<InventoryWorkItem>();

            InventoryWorkItem item;

            while (_queue.TryDequeue(out item))
            {
                list.Add(item);
            }

            return list;
        }
    }
}