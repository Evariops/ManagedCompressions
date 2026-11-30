// Included before the educational decoder (build.sh edu): its ERROR macro calls edu_fail(), edu.c's,
// which does not return.
#if defined(_MSC_VER)
__declspec(noreturn) void edu_fail(void);
#else
__attribute__((noreturn)) void edu_fail(void);
#endif
