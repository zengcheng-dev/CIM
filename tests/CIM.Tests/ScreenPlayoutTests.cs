using CIM.Desktop;

namespace CIM.Tests;

internal static class ScreenPlayoutTests
{
    private sealed class Frame(int sequence) : IDisposable
    {
        public int Sequence => sequence;
        public bool Disposed { get; private set; }
        public void Dispose()
        {
            if (Disposed) throw new Exception("画面释放了两次");
            Disposed = true;
        }
    }

    internal static void Run()
    {
        var fps = new ScreenFrameRate();
        for (int i = 0; i < 240; i++) fps.Record(1000 * i / 60);
        if (fps.Read(3999) != 60 || fps.Read(4499) != 30 || fps.Read(5000) != 0)
            throw new Exception("实测帧率未按最近一秒的实际显示次数统计");
        fps.Record(5100);
        fps.Clear();
        if (fps.Read(5200) != 0) throw new Exception("切换共享者后遗留了旧的帧率");
        var queue = new ScreenPlayout<Frame>();
        // Every second frame arrives late. Subsequent frames arrive almost together.
        const double tick = 1000d / 60;
        for (int i = 0; i < 240; i++)
        {
            double t = tick * i;
            queue.Add(new Frame(i), t + (i % 2 == 0 ? 0 : 12));
            using var frame = queue.Take(t + 13, false);
            if (i == 0 ? frame != null : frame?.Sequence != i - 1)
                throw new Exception("短时抖动导致画面停顿或跳帧");
        }
        using var last = queue.Take(240 * tick + 13, false);
        if (last?.Sequence != 239 || queue.Pending) throw new Exception("静止后的最后一帧遗漏");
        var one = new Frame(1);
        var two = new Frame(2);
        queue.Add(one, 5000);
        queue.Add(two, 5004);
        if (queue.Take(5006, false) != null) throw new Exception("暂停后未重建缓冲");
        queue.Add(new Frame(3), 5010);
        if (!one.Disposed || two.Disposed) throw new Exception("缓冲只应保留两帧");
        using var fresh = queue.Take(5150, false);
        if (!two.Disposed || fresh?.Sequence != 3 || queue.Pending) throw new Exception("卡顿后仍追播旧内容");
        queue.Add(new Frame(4), 5200);
        using var instant = queue.Take(5201, true);
        if (instant?.Sequence != 4) throw new Exception("控制期间应跳过播放等待");
        var previous = new Frame(5);
        queue.Add(previous, 5300);
        queue.Clear();
        if (!previous.Disposed || queue.Take(5350, false) != null) throw new Exception("共享结束后仍显示前一人的画面");
        Console.WriteLine("通过  60 Hz 播放、两帧缓冲、抖动、积压、恢复与切换共享者");
    }
}
