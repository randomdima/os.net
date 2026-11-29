using OsNet.Samples.Vulkan;

// textures [SECONDS] [--check] [--offscreen] [--hold] [--frame N] [--size WxH] [--dump PATH]: a palette uploaded through
// a staging buffer and a pattern a compute shader writes into a storage image, sampled by three quads: linear through a
// combined image sampler, nearest and repeated through a sampled image and a separate sampler (scrolling), linear
// through an immutable sampler. --check compares probes of the first frame with the same sampling on the CPU
// (SampleRun.cs has the other options).
return SampleRun.Run("textures", args, (gpu, format) => new TexturesScene(gpu, format));
