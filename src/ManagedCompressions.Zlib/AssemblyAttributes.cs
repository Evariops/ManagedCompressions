using System.Runtime.CompilerServices;

// Stack buffers are not zeroed on entry. Every stackalloc in this assembly is written before it is
// read: the table builder clears the counts it adds to, and the header reader the code lengths.
[module: SkipLocalsInit]
