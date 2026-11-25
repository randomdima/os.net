// libm entry points imported by the JIT (constant folding of Math intrinsics). Stubs until musl's libm is
// vendored: reaching one panics with its name instead of returning a wrong value.
#include "osnet_native.h"

#define STUB(name, type) type name(type x) { osnet_native_fatal("libm " #name " not implemented"); }
#define STUB2(name, type) type name(type x, type y) { osnet_native_fatal("libm " #name " not implemented"); }

STUB(acos, double) STUB(acosf, float) STUB(acosh, double) STUB(acoshf, float)
STUB(asin, double) STUB(asinf, float) STUB(asinh, double) STUB(asinhf, float)
STUB(atan, double) STUB(atanf, float) STUB(atanh, double) STUB(atanhf, float)
STUB2(atan2, double) STUB2(atan2f, float)
STUB(cbrt, double) STUB(cbrtf, float) STUB(ceil, double) STUB(ceilf, float)
STUB(cos, double) STUB(cosf, float) STUB(cosh, double) STUB(coshf, float)
STUB(exp, double) STUB(expf, float) STUB(floor, double) STUB(floorf, float)
STUB2(fmod, double)
STUB(log, double) STUB(logf, float) STUB(log10, double) STUB(log10f, float) STUB(log2, double) STUB(log2f, float)
STUB2(pow, double) STUB2(powf, float)
STUB(sin, double) STUB(sinf, float) STUB(sinh, double) STUB(sinhf, float)
STUB(sqrt, double) STUB(sqrtf, float) STUB(tan, double) STUB(tanf, float) STUB(tanh, double) STUB(tanhf, float)
STUB(trunc, double) STUB(truncf, float)
int ilogbf(float x) { osnet_native_fatal("libm ilogbf not implemented"); }
