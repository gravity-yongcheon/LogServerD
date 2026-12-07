using System.Globalization;

// 브라우저에서는 큰 사용자 번호를 문자열로 전달해 JavaScript 정밀도 손실을 방지한다.
internal static class AppIdentifiers
{
    public static bool IsValid(int value) => value > 0;
    public static bool TryUserId(string? value, out long userId)
    {
        userId = 0;
        return !string.IsNullOrEmpty(value) && value.All(char.IsAsciiDigit) &&
            long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out userId) && userId > 0;
    }
}
