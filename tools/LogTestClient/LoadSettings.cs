// 부하 입력의 기본값과 범위를 한 곳에서 읽어 화면과 서버 검증에 함께 사용합니다.
public sealed class LoadSettings
{
    public sealed class InputRange
    {
        public int Default { get; set; }
        public int Min { get; set; }
        public int Max { get; set; }
    }

    public Dictionary<string, InputRange> Inputs { get; set; } = new();
    public long MaxTotalEvents { get; set; }
    // 타이머 지연을 보충할 최대 구간. 장시간 정지분은 버려 과도한 순간 부하를 막습니다.
    public int CatchUpWindowMs { get; set; } = 100;

    public static LoadSettings Load(IConfiguration configuration)
    {
        var settings = configuration.GetSection("TestClient:LoadTest").Get<LoadSettings>()
            ?? throw new InvalidOperationException("TestClient:LoadTest 설정이 필요합니다.");
        if (settings.CatchUpWindowMs is < 10 or > 1000)
            throw new InvalidOperationException("LoadTest.CatchUpWindowMs는 10~1000ms여야 합니다.");
        // 실행 중 범위가 바뀌지 않도록 시작 시 한 번 검증한 설정을 사용합니다.
        foreach (var property in NumericProperties())
        {
            if (!settings.Inputs.TryGetValue(property.Name, out var range) || range.Min < 1 ||
                range.Max < range.Min || range.Default < range.Min || range.Default > range.Max)
                throw new InvalidOperationException($"LoadTest.Inputs.{property.Name}: 1 <= Min <= Default <= Max여야 합니다.");
        }
        if (settings.MaxTotalEvents < 1 || settings.MaxTotalEvents > int.MaxValue ||
            (long)settings.Inputs[nameof(LoadOptions.MaxRequests)].Default * settings.Inputs[nameof(LoadOptions.EventsPerRequest)].Default > settings.MaxTotalEvents)
            throw new InvalidOperationException("LoadTest.MaxTotalEvents는 기본 요청 수 × 이벤트 수 이상, Int32 최대값 이하여야 합니다.");
        return settings;
    }

    private static IEnumerable<System.Reflection.PropertyInfo> NumericProperties() =>
        typeof(LoadOptions).GetProperties().Where(p => p.PropertyType == typeof(int) && p.Name != nameof(LoadOptions.AppId));

    public void Validate(LoadOptions value)
    {
        foreach (var property in NumericProperties())
        {
            var range = Inputs[property.Name];
            var number = (int)property.GetValue(value)!;
            if (number < range.Min || number > range.Max)
                throw new ArgumentException($"{property.Name}: {range.Min}~{range.Max} 범위로 입력하세요.");
        }
        if ((long)value.MaxRequests * value.EventsPerRequest > MaxTotalEvents)
            throw new ArgumentException($"최대 요청 수 × 이벤트 수는 {MaxTotalEvents:N0} 이하여야 합니다.");
    }
}
