using System.Runtime.CompilerServices;

// Stack buffers are not zeroed on entry. Every stackalloc in this assembly is written before it is
// read.
[module: SkipLocalsInit]
