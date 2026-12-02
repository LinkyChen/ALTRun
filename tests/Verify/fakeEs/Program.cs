using System;
using System.Text;

// 冒充 Everything 的 es.exe：把固定路径打到 stdout，用来验证调用链与编码解码。
// 刻意用反斜杠 + 中文目录，等价于真实 es.exe 的输出形态。
internal static class FakeEs
{
    private static void Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.WriteLine("C:" + "\\" + "Windows" + "\\" + "notepad.exe");
        Console.WriteLine("C:" + "\\" + "Windows" + "\\" + "System32" + "\\" + "calc.exe");
        Console.WriteLine("C:" + "\\" + "测试目录" + "\\" + "示例文档.txt");
    }
}
