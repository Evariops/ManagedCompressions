using System.Runtime.CompilerServices;

// Stack buffers are not zeroed on entry. Every stackalloc in this assembly is written before it is
// read: the table builders write every cell they later read, and the counters clear what they count.
[module: SkipLocalsInit]
