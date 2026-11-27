/*
 * The encoder venus-protocol's generated driver headers expect (Mesa's vn_cs.h, reduced): one flat buffer, zeroed
 * padding, handles whose value is their object id (as os.net's front end hands them out). Only for vectors.c.
 */

#ifndef VN_CS_H
#define VN_CS_H

#include <assert.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

#include <vulkan/vulkan.h>

typedef uint64_t vn_object_id;

struct vn_cs_encoder {
    uint8_t *cur;
    uint8_t *end;
};

struct vn_cs_decoder {
    const uint8_t *cur;
    const uint8_t *end;
};

static inline bool vn_cs_renderer_protocol_has_api_version(uint32_t api_version) { return true; }
static inline bool vn_cs_renderer_protocol_has_extension(uint32_t ext_number) { return true; }
static inline size_t vn_cs_encoder_get_len(const struct vn_cs_encoder *enc) { return 0; }
static inline bool vn_cs_encoder_reserve(struct vn_cs_encoder *enc, size_t size) { return true; }

static inline void
vn_cs_encoder_write(struct vn_cs_encoder *enc, size_t size, const void *val, size_t val_size)
{
    assert(enc->cur + size <= enc->end && val_size <= size);
    memcpy(enc->cur, val, val_size);
    memset(enc->cur + val_size, 0, size - val_size);
    enc->cur += size;
}

static inline void vn_cs_decoder_set_fatal(struct vn_cs_decoder *dec) { abort(); }

static inline void
vn_cs_decoder_read(struct vn_cs_decoder *dec, size_t size, void *val, size_t val_size)
{
    assert(dec->cur + size <= dec->end);
    memcpy(val, dec->cur, val_size);
    dec->cur += size;
}

static inline void
vn_cs_decoder_peek(struct vn_cs_decoder *dec, size_t size, void *val, size_t val_size)
{
    assert(dec->cur + size <= dec->end);
    memcpy(val, dec->cur, val_size);
}

static inline vn_object_id
vn_cs_handle_load_id(const void **handle, VkObjectType type)
{
    return (vn_object_id)(uintptr_t)*handle;
}

static inline void
vn_cs_handle_store_id(void **handle, vn_object_id id, VkObjectType type)
{
    *handle = (void *)(uintptr_t)id;
}

#endif /* VN_CS_H */
