// zstd's educational decoder (doc/educational_decoder, built by build.sh edu), a strict second oracle
// for ManagedCompressions.Zstd's decoders: written to follow RFC 8878, not to match libzstd's leniencies.
// It reports an error by calling exit(1); build.sh compiles a copy whose ERROR macro calls edu_fail()
// instead, which jumps back to edu_decompress: a refused input is a result, not the end of the process.
// The blocks a refused frame had allocated are not freed: the tests are short-lived.
#include <setjmp.h>
#include <stddef.h>
#include "zstd_decompress.h"

#if defined(_MSC_VER)
#define EDU_EXPORT __declspec(dllexport)
#define EDU_THREAD __declspec(thread)
#else
#define EDU_EXPORT __attribute__((visibility("default")))
#define EDU_THREAD _Thread_local
#endif

static EDU_THREAD jmp_buf *edu_jump;

void edu_fail(void)
{
    longjmp(*edu_jump, 1);
}

// The frames of src decoded into dst, with the dictionary (raw content, or zstd's format) when given:
// the size of the content, or -1 when the decoder refuses the input.
EDU_EXPORT long long edu_decompress(void *dst, size_t dst_len, const void *src, size_t src_len, const void *dict, size_t dict_len)
{
    jmp_buf here;
    jmp_buf *outer = edu_jump;
    dictionary_t *volatile parsed = NULL;
    volatile long long result = -1;
    edu_jump = &here;
    if (setjmp(here) == 0)
    {
        parsed = create_dictionary();
        if (dict_len != 0)
        {
            parse_dictionary(parsed, dict, dict_len);
        }

        result = (long long)ZSTD_decompress_with_dict(dst, dst_len, src, src_len, parsed);
    }

    if (parsed != NULL)
    {
        free_dictionary(parsed);
    }

    edu_jump = outer;
    return result;
}
