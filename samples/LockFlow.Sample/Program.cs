using LockFlow.Abstractions;
using LockFlow.Core;

var locks = new InMemoryDistributedLockProvider();
var sequences = new InMemorySequenceGenerator();

using (var handle = await locks.TryAcquireAsync("inventory:item-42", TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(2)))
{
    if (handle is not null)
    {
        Console.WriteLine($"Acquired lock '{handle.Resource}' token={handle.FencingToken}");
    }
}

var options = new SequenceOptions
{
    Name = "order",
    Scope = "tenant-a",
    Prefix = "ORD",
    Template = "{PREFIX}-{YYYY}{MM}-{SEQ:4}",
    ResetPolicy = SequenceResetPolicy.Monthly
};

var first = await sequences.NextAsync(options);
var second = await sequences.NextAsync(options);
Console.WriteLine($"Allocated: {first.Formatted}, {second.Formatted}");
