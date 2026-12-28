#:project ../src/MicroVM/MicroVM.csproj
// Converts a document with pandoc in a throwaway Linux VM, for example Markdown to Word. The file goes in and the result
// comes out through WriteFileAsync and ReadFileAsync, so the VM needs no shared folder, and it has no network. An app can
// convert content that it only has in memory in the same way.
//
//   dotnet run samples/convert.cs -- README.md README.docx
//   dotnet run samples/convert.cs -- README.md README.html README.epub   # several results from one VM
//
// The file extensions choose the formats.

using MicroVM;

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: convert <input> <output>...");
    return 2;
}
byte[] document = await File.ReadAllBytesAsync(args[0]);

await using LinuxVm vm = await LinuxVm.StartAsync(
    new()
    {
        Image = "pandoc/minimal",
        StartMainProcess = false, // no main process: pandoc runs once for each output, below
        Network = null,
    }
);

string input = "/work/input" + Path.GetExtension(args[0]);
await vm.WriteFileAsync(input, document); // creates /work too

foreach (string output in args[1..])
{
    // From here, so a first run that downloads the image doesn't use up the time.
    using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
    string result = "/work/output" + Path.GetExtension(output);
    ExecResult pandoc = await vm.ExecAsync(
        ["pandoc", "--standalone", input, "-o", result],
        timeout.Token
    );
    Console.Error.Write(GuestText.Clean(pandoc.StandardError)); // warnings too, such as an unknown extension's
    if (pandoc.ExitCode != 0)
        return pandoc.ExitCode;

    byte[] converted = await vm.ReadFileAsync(result, timeout.Token);
    await File.WriteAllBytesAsync(output, converted);
    Console.WriteLine($"{output}: {converted.Length:N0} bytes");
}
return 0;
