using OsNet.Samples.Vulkan;

// triangle [SECONDS] [--check] [--offscreen] [--hold] [--frame N] [--size WxH] [--dump PATH]: a turning triangle drawn by
// Vulkan graphics through an unmodified binding and presented through a VK_KHR_display swapchain on the screen the host
// lends (off screen when there is none, or with --offscreen). --check checks the first frame without comparing it
// exactly: background around the triangle, the corners' colours near the corners, their mix inside (SampleRun.cs has
// the other options).
return SampleRun.Run("triangle", args, (gpu, format) => new TriangleScene(gpu, format));
