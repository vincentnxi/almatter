// Generates Almatter's own notification sounds (app/Almatter.App/Assets/Sounds)
// as 16-bit mono WAV files, from formulas alone: no recording or sample goes in,
// so the sounds are the project's own work, under its MIT licence.
//
//   dotnet run tools/generate-notification-sounds.cs -- app/Almatter.App/Assets/Sounds
using System;
using System.IO;

const int Rate = 44100;
string outDir = args.Length > 0 ? args[0] : ".";
Directory.CreateDirectory(outDir);

// Soft attack (avoids clicks) then exponential decay, with a final fade to zero.
static double Env(double t, double attack, double decay, double total)
{
    if (t < 0) return 0;
    double a = t < attack ? Math.Sin(Math.PI / 2 * t / attack) : 1.0;
    double d = Math.Exp(-(t - Math.Min(t, attack)) / decay);
    double fadeStart = total - 0.03;
    double f = t > fadeStart ? Math.Max(0, (total - t) / 0.03) : 1.0;
    return a * d * f;
}

// A note made of partials: (frequency ratio, relative amplitude, decay multiplier).
static double Note(double t, double freq, (double r, double a, double dm)[] parts, double attack, double decay, double total)
{
    if (t < 0) return 0;
    double s = 0;
    foreach (var p in parts)
        s += p.a * Math.Sin(2 * Math.PI * freq * p.r * t) * Env(t, attack, decay * p.dm, total);
    return s;
}

void Save(string name, double seconds, Func<double, double> f, double peak = 0.32)
{
    int n = (int)(seconds * Rate);
    var buf = new double[n];
    double max = 1e-9;
    for (int i = 0; i < n; i++) { buf[i] = f((double)i / Rate); max = Math.Max(max, Math.Abs(buf[i])); }
    using var w = new BinaryWriter(File.Create(Path.Combine(outDir, name)));
    w.Write("RIFF"u8); w.Write(36 + n * 2); w.Write("WAVE"u8);
    w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
    w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16);
    w.Write("data"u8); w.Write(n * 2);
    for (int i = 0; i < n; i++) w.Write((short)Math.Round(buf[i] / max * peak * 32767));
}

// 1. Goutte: a short sine whose pitch slides down, like a drop of water.
Save("drop.wav", 0.35, t =>
{
    double f0 = 1100, f1 = 620, k = 18;
    double phase = 2 * Math.PI * (f1 * t + (f0 - f1) * (1 - Math.Exp(-k * t)) / k);
    return Math.Sin(phase) * Env(t, 0.004, 0.07, 0.35);
});

// 2. Carillon doux: two soft bell notes, E5 then A5.
var bell = new (double, double, double)[] { (1, 1, 1), (2.0, 0.18, 0.6), (3.01, 0.06, 0.4) };
Save("chime.wav", 0.9, t =>
    Note(t, 659.25, bell, 0.006, 0.22, 0.9) * 0.8 +
    Note(t - 0.13, 880.0, bell, 0.006, 0.28, 0.77));

// 3. Verre: one clear, high glassy tone with inharmonic overtones.
Save("glass.wav", 0.7, t =>
    Note(t, 1318.5, new (double, double, double)[] { (1, 1, 1), (2.76, 0.12, 0.35), (5.4, 0.03, 0.2) }, 0.005, 0.2, 0.7), 0.26);

// 4. Bois feutré: two quick, low marimba-like taps.
var wood = new (double, double, double)[] { (1, 1, 1), (3.93, 0.1, 0.25) };
Save("wood.wav", 0.45, t =>
    Note(t, 587.3, wood, 0.003, 0.06, 0.45) +
    Note(t - 0.09, 784.0, wood, 0.003, 0.08, 0.36));

// 5. Souffle: a gentle fifth (A4 + E5) that fades in and out, the softest one.
Save("breath.wav", 0.9, t =>
    Note(t, 440, new (double, double, double)[] { (1, 1, 1), (1.5, 0.6, 1), (2, 0.08, 0.6) }, 0.05, 0.25, 0.9), 0.28);

// 6. Bulle: a short rising pop, light and friendly.
Save("bubble.wav", 0.25, t =>
{
    double f0 = 450, f1 = 900, k = 25;
    double phase = 2 * Math.PI * (f1 * t - (f1 - f0) * (1 - Math.Exp(-k * t)) / k);
    return Math.Sin(phase) * Env(t, 0.004, 0.05, 0.25);
});

Console.WriteLine("ok");
