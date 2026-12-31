using System;
using System.IO;

/// <summary>Runs one downloaded voice model for Studio in its own process.
/// Writes READY, then answers each block of 7,680 float samples with a sample count and that many samples. All audio is 48 kHz mono.</summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        try
        {
            if (Array.IndexOf(args, "--speak") >= 0) return Speaker.Serve(args);
            if (args.Length > 0 && args[0] == "--studio-transcribe-v1") return Transcriber.Serve(args);
            if (Array.IndexOf(args, "--transcribe") >= 0) return Transcriber.Run(args);
            // Checks add --backend cpu, for PCs without a GPU.
            bool cpu = args.Length == 10 && args[8] == "--backend" && args[9] == "cpu";
            if (args.Length != 8 && !cpu || args[0] != "--engine" || args[2] != "--family" || args[4] != "--model" || args[6] != "--reference")
                throw new ArgumentException("Expected --engine <folder> --family <name> --model <file> --reference <wav>.");
            AudioCpp.Load(args[1]);
            using var converter = Converter.Open(args[3], args[5], args[7], cpu);
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            byte[] ready = { (byte)'R', (byte)'E', (byte)'A', (byte)'D', (byte)'Y', (byte)'\n' };
            output.Write(ready, 0, ready.Length);
            output.Flush();

            var request = new byte[Converter.BlockSamples * sizeof(float)];
            var samples = new float[Converter.BlockSamples];
            while (Fill(input, request))
            {
                Buffer.BlockCopy(request, 0, samples, 0, request.Length);
                float[] converted = converter.Run(samples);
                var response = new byte[sizeof(int) + converted.Length * sizeof(float)];
                BitConverter.GetBytes(converted.Length).CopyTo(response, 0);
                Buffer.BlockCopy(converted, 0, response, sizeof(int), response.Length - sizeof(int));
                output.Write(response, 0, response.Length);
                output.Flush();
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static bool Fill(Stream input, byte[] block)
    {
        int count = 0;
        while (count < block.Length)
        {
            int read = input.Read(block, count, block.Length - count);
            if (read == 0) return false;
            count += read;
        }
        return true;
    }
}
