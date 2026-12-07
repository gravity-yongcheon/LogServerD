// OS 타이머가 늦게 깨어나도 경과 시간에 해당하는 전송 기회를 계산합니다.
// 긴 정지 뒤 무제한 몰아 보내지 않도록 보충 구간을 제한합니다.
public sealed class LoadPacer(int rate, int catchUpWindowMs)
{
    private long accounted;
    public (int Due, long Missed) Take(TimeSpan elapsed)
    {
        // 정수 tick 계산으로 부동소수점 반올림에 따른 전송 기회 누락을 막습니다.
        var scheduled = (long)((Int128)elapsed.Ticks * rate / TimeSpan.TicksPerSecond) + 1;
        var due = Math.Max(0, scheduled - accounted);
        accounted = Math.Max(accounted, scheduled);
        var limit = Math.Max(1, (long)Math.Ceiling(rate * (catchUpWindowMs / 1000d)));
        var dispatch = (int)Math.Min(due, limit);
        return (dispatch, due - dispatch);
    }
}
