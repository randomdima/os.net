using OsNet.Samples.Vulkan;

// cubes [SECONDS] [--check] [--offscreen] [--hold] [--frame N] [--size WxH] [--dump PATH]: four turning cubes drawn in
// depth with one indexed, instanced draw, under a translucent band blended over them, presented through a VK_KHR_display
// swapchain on the screen the host lends (off screen when there is none, or with --offscreen). --check looks at the
// first frame: background in the corners, the front cube in front of the one drawn after it, the band blended over the
// background (SampleRun.cs has the other options).
return SampleRun.Run("cubes", args, (gpu, format) => new CubesScene(gpu, format));
