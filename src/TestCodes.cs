namespace HidProbe
{
    // These version 1 QR matrices match TestCodes.html and use level Q error correction. The renderer adds the quiet zone.
    // 内置测试卡与 TestCodes.html 使用相同的 QR 版本 1、Q 级纠错矩阵。绘制时另留静区。
    internal static class TestCodes
    {
        internal static readonly string[] Text = { "000", "abcdef", "MI01-7K39" };
        internal static readonly int[][] Rows = {
            // Numeric sample 000
            // 纯数字样本 000
            new int[] {
                0x1fdb7f, 0x104f41, 0x17595d, 0x17575d, 0x174a5d, 0x105441, 0x1fd57f,
                0x001b00, 0x0afaed, 0x0e09aa, 0x097a77, 0x033df3, 0x0377e5, 0x001fd4,
                0x1fdb5b, 0x105146, 0x1744c7, 0x175ce3, 0x174eed, 0x10572a, 0x1fc4a4,
            },
            // Lowercase sample abcdef
            // 小写字母样本 abcdef
            new int[] {
                0x1fc87f, 0x105141, 0x17475d, 0x175e5d, 0x175a5d, 0x104b41, 0x1fd57f,
                0x001e00, 0x0bddda, 0x163b54, 0x0e49db, 0x042b06, 0x04d44b, 0x001306,
                0x1fcef8, 0x10588c, 0x175a4b, 0x175b04, 0x17445f, 0x105cef, 0x1fce10,
            },
            // Mixed sample MI01-7K39
            // 混合样本 MI01-7K39
            new int[] {
                0x1fdb7f, 0x105b41, 0x17525d, 0x17575d, 0x175c5d, 0x104e41, 0x1fd57f,
                0x001900, 0x0d685f, 0x00096a, 0x09e415, 0x0e2a69, 0x075956, 0x0010b9,
                0x1fd8d8, 0x104c86, 0x175ac7, 0x174c56, 0x175519, 0x10546b, 0x1fc56d,
            },
        };
    }
}
