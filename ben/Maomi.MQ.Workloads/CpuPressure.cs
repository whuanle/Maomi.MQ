// <copyright file="CpuPressure.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

// Dedicated threads keep this load independent of the asynchronous client thread pool.
internal sealed class CpuPressure : IDisposable
{
    private readonly CancellationTokenSource _stop;
    private readonly List<Thread> _threads = new(4);

    public CpuPressure(int workers, CancellationToken token)
    {
        if (workers is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(workers));
        token.ThrowIfCancellationRequested();
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var stopping = _stop.Token;
        try
        {
            for (int i = 0; i < workers; i++)
            {
                var thread = new Thread(() =>
                {
                    while (!stopping.IsCancellationRequested)
                        Thread.SpinWait(2048);
                }) { IsBackground = true, Name = $"workload-cpu-{i}" };
                thread.Start();
                _threads.Add(thread);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal int Active => _threads.Count(t => t.IsAlive);

    public void Dispose()
    {
        _stop.Cancel();
        // Keep shutdown bounded even if a test container is heavily throttled.
        foreach (var thread in _threads) thread.Join(250);
        _stop.Dispose();
    }
}
