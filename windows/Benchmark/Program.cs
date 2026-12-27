using System.Diagnostics;
using Flick;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;

if (!args.Contains("--capture"))
{
    Console.WriteLine("Pass --capture to benchmark desktop capture with system audio and mic. Nothing is saved.");
    return;
}
using var window = new NativeWindow(new NativeWindowSettings
{
    ClientSize = new Vector2i(1920, 1080), Title = "Flick GPU benchmark · Esc to stop",
    API = OpenTK.Windowing.Common.ContextAPI.OpenGL, APIVersion = new Version(3, 3)
});
window.Context.MakeCurrent();
GL.LoadBindings(new GLFWBindingsContext());
window.Context.SwapInterval = 0;
Console.WriteLine(GL.GetString(StringName.Renderer));
int program = GL.CreateProgram();
void Attach(ShaderType kind, string source)
{
    var shader = GL.CreateShader(kind);
    GL.ShaderSource(shader, source);
    GL.CompileShader(shader);
    GL.GetShader(shader, ShaderParameter.CompileStatus, out var compiled);
    if (compiled == 0) throw new Exception(GL.GetShaderInfoLog(shader));
    GL.AttachShader(program, shader);
    GL.DeleteShader(shader);
}
Attach(ShaderType.VertexShader, """
    #version 330 core
    void main() {
        vec2 p = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2);
        gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
    }
    """);
Attach(ShaderType.FragmentShader, """
    #version 330 core
    uniform float t;
    uniform int steps;
    out vec4 color;
    void main() {
        vec2 uv = (gl_FragCoord.xy-vec2(960,540))/1080.0;
        vec2 p = uv;
        float a = 0.0;
        for (int i=0;i<steps;i++) {
            p = mat2(.96,.28,-.28,.96)*p + .014*sin(5.*p.yx+t);
            a += cos(14.*p.x)*sin(10.*p.y);
        }
        float light = smoothstep(-.48,.48,a/float(steps));
        color = vec4(mix(vec3(.03,.08,.18),vec3(.12,.7,.8),light),1.);
    }
    """);
GL.LinkProgram(program);
GL.GetProgram(program, GetProgramParameterName.LinkStatus, out var linked);
if (linked == 0) throw new Exception(GL.GetProgramInfoLog(program));
GL.UseProgram(program);
GL.BindVertexArray(GL.GenVertexArray());
var time = GL.GetUniformLocation(program, "t");
var steps = GL.GetUniformLocation(program, "steps");
const int iterations = 974;
var recorder = new ReplayRecorder();
double Sample(double seconds, bool report)
{
    GL.Uniform1(steps, iterations);
    var frames = new List<double>(4096);
    var timer = Stopwatch.StartNew();
    double last = 0;
    while (last < seconds)
    {
        window.ProcessEvents(0);
        if (window.IsExiting || window.IsKeyDown(Keys.Escape)) throw new OperationCanceledException();
        GL.Uniform1(time, (float)last * .35f);
        GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
        window.Context.SwapBuffers();
        GL.Finish();
        double now = timer.Elapsed.TotalSeconds;
        frames.Add((now - last) * 1000);
        last = now;
    }
    var fps = frames.Count / last;
    if (report)
    {
        frames.Sort();
        Console.WriteLine($"{recorder.Status} | {fps:F2} FPS | p99 {frames[(int)(frames.Count*.99)]:F2} ms | buffer {recorder.BufferedSeconds:F1}s");
    }
    return fps;
}
try
{
    Sample(4, false);
    Console.WriteLine($"Fixed workload: {iterations} iterations, {window.FramebufferSize}, swap interval 0");
    List<double> baseline = [], capture = [];
    foreach (var on in new[] { false, true, true, false, true, false })
    {
        if (on && !recorder.IsRunning) recorder.StartAsync(new RecorderSettings()).GetAwaiter().GetResult();
        if (!on && recorder.IsRunning) recorder.StopAsync().GetAwaiter().GetResult();
        Sample(2, false);
        var before = recorder.BufferedSeconds;
        var fps = Sample(6, true);
        if (on && recorder.BufferedSeconds - before < 5.5) throw new Exception("Capture stopped advancing");
        (on ? capture : baseline).Add(fps);
    }
    Console.WriteLine($"Average FPS loss {100 * (1 - capture.Average()/baseline.Average()):F2}%");
}
catch (OperationCanceledException) { Console.WriteLine("Canceled"); }
finally { recorder.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
