using System.IO.Pipes;
using System.Runtime.InteropServices;
using Arca.Core;

if (args.Length != 2 || args[0] != PictureDecoder.Switch) return 2;
using var pipe = new NamedPipeClientStream(".", args[1], PipeDirection.InOut, PipeOptions.CurrentUserOnly);
pipe.Connect(10_000);
var kept = new List<IntPtr>();
while (true)
{
    var head = new byte[PictureDecoder.RequestHeader];
    pipe.ReadExactly(head);
    var file = new byte[BitConverter.ToInt32(head, 12)];
    pipe.ReadExactly(file);
    switch ((char)file[0])
    {
        case 'g': Answer(PictureStatus.Ok, 2, 1, 8); break;                    // good
        default: Answer(PictureStatus.Unreadable, 0, 0, 0); break;             // no picture at all
        case 'd': Answer(PictureStatus.Unreadable, 0, 0, 0); break;            // damaged
        case 'c': Environment.Exit(3); break;                                  // crashes
        case 'h': Thread.Sleep(Timeout.Infinite); break;                       // hangs
        case 's':                                                              // "s" and a path: hangs the first time, then is good
            var mark = System.Text.Encoding.UTF8.GetString(file, 1, file.Length - 1);
            if (File.Exists(mark)) { Answer(PictureStatus.Ok, 2, 1, 8); break; }
            File.WriteAllText(mark, "");
            Thread.Sleep(Timeout.Infinite);
            break;
        case 'l': Answer(PictureStatus.Ok, 1_000_000, 1_000_000, 8); break;    // lies about the size
        case 'n': Answer(PictureStatus.Ok, 2, 1, int.MaxValue); break;         // promises more than it sends
        case 'm':                                                              // takes all the memory it can get
            while (true)
            {
                try { kept.Add(Marshal.AllocHGlobal(8 << 20)); }
                catch (OutOfMemoryException) { Environment.Exit(4); }
            }
    }
}

void Answer(PictureStatus status, int width, int height, int length)
{
    foreach (var field in new[] { (int)status, width, height, 0, length }) pipe.Write(BitConverter.GetBytes(field));
    if (length == 8) pipe.Write(new byte[8]);
}
