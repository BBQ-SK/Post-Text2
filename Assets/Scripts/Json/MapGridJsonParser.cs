using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

/// <summary>
/// 只负责从标准 JSON 中读取形如 "grid": [[0, 1], [2, 99]] 的整数二维数组。
/// Unity 自带的 JsonUtility 不支持 int[][]，因此这里保留 JsonUtility 读取普通字段，
/// 二维数组则交给这个轻量解析器，不需要额外安装 JSON 插件。
/// </summary>
internal static class MapGridJsonParser
{
    public static int[][] ParseGrid(string json, string propertyName = "grid")
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new FormatException("JSON 内容为空。");

        int index = FindPropertyValue(json, propertyName);
        if (index < 0)
            throw new FormatException($"JSON 中缺少 \"{propertyName}\" 二维数组。");

        SkipWhitespace(json, ref index);
        Expect(json, ref index, '[');

        var rows = new List<int[]>();
        SkipWhitespace(json, ref index);

        if (TryConsume(json, ref index, ']'))
            throw new FormatException($"\"{propertyName}\" 不能为空数组。");

        while (true)
        {
            rows.Add(ParseRow(json, ref index, rows.Count));
            SkipWhitespace(json, ref index);

            if (TryConsume(json, ref index, ']'))
                break;

            Expect(json, ref index, ',');
            SkipWhitespace(json, ref index);
        }

        int columnCount = rows[0].Length;
        if (columnCount == 0)
            throw new FormatException($"\"{propertyName}\" 的行不能为空。");

        for (int row = 1; row < rows.Count; row++)
        {
            if (rows[row].Length != columnCount)
            {
                throw new FormatException(
                    $"\"{propertyName}\" 必须是矩形：第 1 行有 {columnCount} 列，" +
                    $"第 {row + 1} 行有 {rows[row].Length} 列。");
            }
        }

        return rows.ToArray();
    }

    private static int[] ParseRow(string json, ref int index, int rowIndex)
    {
        SkipWhitespace(json, ref index);
        Expect(json, ref index, '[');

        var values = new List<int>();
        SkipWhitespace(json, ref index);

        if (TryConsume(json, ref index, ']'))
            return values.ToArray();

        while (true)
        {
            values.Add(ParseInteger(json, ref index, rowIndex, values.Count));
            SkipWhitespace(json, ref index);

            if (TryConsume(json, ref index, ']'))
                break;

            Expect(json, ref index, ',');
            SkipWhitespace(json, ref index);
        }

        return values.ToArray();
    }

    private static int ParseInteger(string json, ref int index, int row, int column)
    {
        SkipWhitespace(json, ref index);
        int start = index;

        if (index < json.Length && (json[index] == '-' || json[index] == '+'))
            index++;

        while (index < json.Length && char.IsDigit(json[index]))
            index++;

        string token = json.Substring(start, index - start);
        if (!int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
        {
            throw new FormatException(
                $"grid 第 {row + 1} 行、第 {column + 1} 列不是有效整数（字符位置 {start}）。");
        }

        if (value < 0)
        {
            throw new FormatException(
                $"grid 第 {row + 1} 行、第 {column + 1} 列不能是负数：{value}。");
        }

        return value;
    }

    private static int FindPropertyValue(string json, string propertyName)
    {
        int index = 0;
        while (index < json.Length)
        {
            if (json[index] != '"')
            {
                index++;
                continue;
            }

            string name = ReadJsonString(json, ref index);
            int probe = index;
            SkipWhitespace(json, ref probe);

            if (probe < json.Length && json[probe] == ':' && name == propertyName)
                return probe + 1;
        }

        return -1;
    }

    private static string ReadJsonString(string json, ref int index)
    {
        Expect(json, ref index, '"');
        var builder = new StringBuilder();

        while (index < json.Length)
        {
            char c = json[index++];
            if (c == '"')
                return builder.ToString();

            if (c != '\\')
            {
                builder.Append(c);
                continue;
            }

            if (index >= json.Length)
                throw new FormatException("JSON 字符串末尾存在不完整的转义符。");

            char escaped = json[index++];
            switch (escaped)
            {
                case '"': builder.Append('"'); break;
                case '\\': builder.Append('\\'); break;
                case '/': builder.Append('/'); break;
                case 'b': builder.Append('\b'); break;
                case 'f': builder.Append('\f'); break;
                case 'n': builder.Append('\n'); break;
                case 'r': builder.Append('\r'); break;
                case 't': builder.Append('\t'); break;
                case 'u':
                    if (index + 4 > json.Length)
                        throw new FormatException("JSON 字符串中存在不完整的 Unicode 转义。");

                    string hex = json.Substring(index, 4);
                    if (!ushort.TryParse(hex, NumberStyles.HexNumber,
                                        CultureInfo.InvariantCulture, out ushort code))
                        throw new FormatException($"无效的 Unicode 转义：\\u{hex}");

                    builder.Append((char)code);
                    index += 4;
                    break;
                default:
                    throw new FormatException($"JSON 字符串中存在无效转义：\\{escaped}");
            }
        }

        throw new FormatException("JSON 字符串缺少结束引号。");
    }

    private static void SkipWhitespace(string text, ref int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
            index++;
    }

    private static bool TryConsume(string text, ref int index, char expected)
    {
        if (index >= text.Length || text[index] != expected)
            return false;

        index++;
        return true;
    }

    private static void Expect(string text, ref int index, char expected)
    {
        if (index >= text.Length || text[index] != expected)
        {
            string actual = index < text.Length ? $"'{text[index]}'" : "文件结尾";
            throw new FormatException(
                $"JSON 格式错误：字符位置 {index} 应为 '{expected}'，实际为 {actual}。");
        }

        index++;
    }
}
