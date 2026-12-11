/*
 * ZonderqOS EFI BootGuard, x86_64 UEFI only.
 *
 * Runs BEFORE Limine and BEFORE a potentially corrupted kernel ELF. Scans
 * ONLY FAT volumes labelled ZONDERQDATA, and requires a magic boot-state
 * header plus BOOTGUARD_PREBOOT=1. Writes a single ASCII digit to the boot
 * attempt / fallback flag, flushes it, sets a one-shot Limine entry via the
 * Boot Loader Interface, then chainloads the original Limine EFI executable.
 *
 * No automatic install: EFI replacement must be staged on an isolated test
 * image, validated on QEMU/OVMF and approved before real hardware deployment.
 * The old Limine BOOTX64.EFI must be preserved as LIMINE.EFI.
 */
#include <efi.h>
#include <efilib.h>
#include "bootguard_policy.h"
#include "bootguard_elf.h"

#define BOOT_STATE_PATH L"\\boot\\boot_state.cfg"
#define LIMINE_EFI_PATH L"\\EFI\\BOOT\\LIMINE.EFI"
#define LIMINE_VENDOR_EFI_PATH L"\\EFI\\zonderq\\LIMINE.EFI"
#define STATE_LIMIT 4096

static EFI_GUID bli_guid = {
    0x4a67b082, 0x0a4c, 0x41cf,
    {0xb6, 0xc7, 0x44, 0x0b, 0x29, 0xbb, 0x8c, 0x4f}
};

static EFI_GUID efi_global_var_guid = {
    0x8be4df61, 0x93ca, 0x11d2,
    {0xaa, 0x0d, 0x00, 0xe0, 0x98, 0x03, 0x2b, 0x8c}
};

static int key_equal(const CHAR8 *line, UINTN len, const char *key) {
    UINTN i = 0;
    while (key[i] != 0 && i < len && line[i] == (CHAR8)key[i]) i++;
    return key[i] == 0 && i < len && line[i] == '=';
}

/* Find one specific key, refusing duplicates and multi-line values. */
static int find_value(const CHAR8 *data, UINTN length, const char *key,
                      UINTN *offset, UINTN *size) {
    UINTN start = 0;
    int matches = 0;
    while (start < length) {
        UINTN end = start;
        while (end < length && data[end] != '\n' && data[end] != '\r') end++;
        if (key_equal(data + start, end - start, key)) {
            UINTN keylen = 0;
            while (key[keylen]) keylen++;
            *offset = start + keylen + 1;
            *size = end - *offset;
            matches++;
        }
        start = end;
        while (start < length && (data[start] == '\n' || data[start] == '\r')) start++;
    }
    return matches == 1;
}

static int read_char_field(const CHAR8 *data, UINTN length,
                           const char *key, char *value) {
    UINTN at=0, n=0;
    if (!find_value(data,length,key,&at,&n) || n != 1) return 0;
    *value = (char)data[at];
    return 1;
}

static int read_state(const CHAR8 *data, UINTN length,
                      zq_boot_state *s) {
    const CHAR8 magic[] = "# ZonderqOS A/B Bootloader State Configuration";
    UINTN i=0, pos=0, n=0;
    if (length < sizeof(magic)-1) return 0;
    for (i=0; i<sizeof(magic)-1; i++)
        if (data[i] != magic[i]) return 0;
    if (!read_char_field(data,length,"ACTIVE_SLOT",&s->active) ||
        !read_char_field(data,length,"FALLBACK_SLOT",&s->fallback))
        return 0;

    if (!find_value(data,length,"PENDING_SLOT",&pos,&n) || n > 1)
        return 0;
    s->pending = n ? (char)data[pos] : 0;
    char digit;
    if (!read_char_field(data,length,"BOOT_ATTEMPTS",&digit) ||
        digit < '0' || (unsigned)(digit - '0') > ZQ_MAX_PENDING_ATTEMPTS)
        return 0;
    s->attempts = (unsigned)(digit - '0');
    if (!read_char_field(data,length,"BOOTGUARD_PREBOOT",&digit) ||
        (digit != '0' && digit != '1'))
        return 0;
    s->enabled = digit == '1';
    if (!read_char_field(data,length,"BOOTGUARD_FALLBACK",&digit) ||
        (digit != '0' && digit != '1'))
        return 0;
    s->recovery_requested = digit == '1';
    return 1;
}

static int is_labelled_volume(EFI_FILE_HANDLE root) {
    /* EFI_FILE_SYSTEM_INFO is variable-sized, aligned scratch buffer. */
    UINT64 info[128];
    UINTN size = sizeof(info);
    EFI_STATUS status = uefi_call_wrapper(root->GetInfo, 4, root,
                                          &gEfiFileSystemInfoGuid,
                                          &size, (VOID*)info);
    if (EFI_ERROR(status)) return 0;
    EFI_FILE_SYSTEM_INFO *fs = (EFI_FILE_SYSTEM_INFO*)info;
    return StrCmp(fs->VolumeLabel, L"ZONDERQDATA") == 0;
}

/* Keep the selected volume root open for on-disk ELF verification.
 * Refuse ambiguous ZONDERQDATA state volumes (never pick a random disk).
 * Falls back to read-only file open when the boot medium is write-protected.
 */
static EFI_STATUS open_state(EFI_FILE_HANDLE *result,
                             EFI_FILE_HANDLE *selected_root,
                             int *is_read_only) {
    EFI_HANDLE *volumes = NULL;
    UINTN count = 0;
    EFI_STATUS status = uefi_call_wrapper(
        BS->LocateHandleBuffer, 5, ByProtocol,
        &gEfiSimpleFileSystemProtocolGuid, NULL, &count, &volumes);
    if (EFI_ERROR(status)) return status;

    *result = NULL;
    *selected_root = NULL;
    *is_read_only = 0;
    UINTN found = 0;
    UINTN labelled = 0;
    for (UINTN i = 0; i < count; i++) {
        EFI_SIMPLE_FILE_SYSTEM_PROTOCOL *fs = NULL;
        EFI_FILE_HANDLE root = NULL, file = NULL;
        int vol_ro = 0;
        status = uefi_call_wrapper(BS->HandleProtocol, 3, volumes[i],
                                   &gEfiSimpleFileSystemProtocolGuid, (VOID**)&fs);
        if (EFI_ERROR(status) || fs == NULL) continue;
        status = uefi_call_wrapper(fs->OpenVolume, 2, fs, &root);
        if (EFI_ERROR(status) || root == NULL) continue;
        if (is_labelled_volume(root)) {
            labelled++;
            status = uefi_call_wrapper(root->Open, 5, root, &file,
                    BOOT_STATE_PATH, EFI_FILE_MODE_READ|EFI_FILE_MODE_WRITE, 0);
            if (EFI_ERROR(status) || file == NULL) {
                file = NULL;
                status = uefi_call_wrapper(root->Open, 5, root, &file,
                        BOOT_STATE_PATH, EFI_FILE_MODE_READ, 0);
                if (!EFI_ERROR(status) && file != NULL)
                    vol_ro = 1;
            }
            if (!EFI_ERROR(status) && file != NULL) {
                found++;
                if (found == 1) {
                    *result = file;
                    *selected_root = root;
                    *is_read_only = vol_ro;
                    root = NULL; /* retained by caller */
                } else {
                    uefi_call_wrapper(file->Close, 1, file);
                }
            }
        }
        if (root != NULL)
            uefi_call_wrapper(root->Close, 1, root);
    }
    uefi_call_wrapper(BS->FreePool, 1, volumes);
    // A duplicate FAT label is ambiguous even if only one copy has a
    // boot_state.cfg. Limine fslabel() may choose the other volume.
    if (found != 1 || labelled != 1) {
        if (*result != NULL) {
            uefi_call_wrapper((*result)->Close, 1, *result);
            *result = NULL;
        }
        if (*selected_root != NULL) {
            uefi_call_wrapper((*selected_root)->Close, 1, *selected_root);
            *selected_root = NULL;
        }
        *is_read_only = 0;
        return labelled > 1 ? EFI_SECURITY_VIOLATION : EFI_NOT_FOUND;
    }
    return EFI_SUCCESS;
}

/* Read the real image from the unique managed volume, not a host-supplied
 * test byte array or the merely configured Limine path.
 */
static int slot_has_valid_elf(EFI_FILE_HANDLE root, char slot) {
    if (root == NULL || (slot != 'A' && slot != 'B')) return 0;
    CHAR16 *path = slot == 'A'
        ? L"\\boot\\slot_a\\ZonderqOS.elf"
        : L"\\boot\\slot_b\\ZonderqOS.elf";
    EFI_FILE_HANDLE file = NULL;
    EFI_STATUS status = uefi_call_wrapper(root->Open, 5, root, &file,
                                          path, EFI_FILE_MODE_READ, 0);
    if (EFI_ERROR(status) || file == NULL) return 0;

    UINT64 buffer[128];
    UINTN info_length = sizeof(buffer);
    status = uefi_call_wrapper(file->GetInfo, 4, file,
                               &gEfiFileInfoGuid, &info_length, (VOID*)buffer);
    int valid = 0;
    if (!EFI_ERROR(status)) {
        EFI_FILE_INFO *info = (EFI_FILE_INFO *)buffer;
        if (info->FileSize >= 120u && info->FileSize <= (UINT64)512*1024*1024) {
            UINT8 header[64];
            UINTN length = sizeof(header);
            status = uefi_call_wrapper(file->Read, 3, file, &length, header);
            if (!EFI_ERROR(status) && length == sizeof(header) &&
                zq_elf64_x64_header_valid(header, info->FileSize)) {
                unsigned long long phoff = zq_elf64_read_u64(header + 32);
                unsigned int phentsize = zq_elf64_read_u16(header + 54);
                unsigned int phnum = zq_elf64_read_u16(header + 56);
                if (phnum <= 256u && phentsize <= 4096u) {
                    valid = 1;
                    for (unsigned int i = 0; i < phnum; i++) {
                        UINT64 ph_pos = (UINT64)phoff +
                            (UINT64)i * (UINT64)phentsize;
                        UINT8 phdr[56];
                        UINTN ph_len = sizeof(phdr);
                        status = uefi_call_wrapper(file->SetPosition, 2, file,
                                                   ph_pos);
                        if (EFI_ERROR(status)) {
                            valid = 0;
                            break;
                        }
                        status = uefi_call_wrapper(file->Read, 3, file,
                                                   &ph_len, phdr);
                        if (EFI_ERROR(status) || ph_len != sizeof(phdr) ||
                            !zq_elf64_x64_phdr_valid(phdr, info->FileSize)) {
                            valid = 0;
                            break;
                        }
                    }
                }
            }
        }
    }
    uefi_call_wrapper(file->Close, 1, file);
    return valid;
}

static int write_digit(EFI_FILE_HANDLE file, const CHAR8 *data, UINTN length,
                       const char *key, char value) {
    UINTN pos=0, n=0, size=1;
    if (!find_value(data,length,key,&pos,&n) || n!=1) return 0;
    EFI_STATUS status = uefi_call_wrapper(file->SetPosition, 2, file, (UINT64)pos);
    if (EFI_ERROR(status)) return 0;
    CHAR8 digit = (CHAR8)value;
    status = uefi_call_wrapper(file->Write, 3, file, &size, &digit);
    if (EFI_ERROR(status) || size != 1) return 0;
    status = uefi_call_wrapper(file->Flush, 1, file);
    return !EFI_ERROR(status);
}

static void clear_one_shot(void) {
    uefi_call_wrapper(RT->SetVariable, 5,
        L"LoaderEntryOneShot", &bli_guid,
        0, 0, NULL);
}

static EFI_STATUS configure_one_shot(char slot, int simulate_nvram_fail) {
    if (simulate_nvram_fail)
        return EFI_WRITE_PROTECTED;
    /* Stable Limine entry names are defined by BootSlotManager.SyncLimineConfig.
       These are Boot Loader Interface entry paths, not user-controlled data. */
    CHAR16 *entry = slot == 'A' ? L"ZonderqOS Slot A" : L"ZonderqOS Slot B";
    UINTN length = (StrLen(entry) + 1) * sizeof(CHAR16);
    return uefi_call_wrapper(RT->SetVariable, 5,
        L"LoaderEntryOneShot", &bli_guid,
        EFI_VARIABLE_BOOTSERVICE_ACCESS | EFI_VARIABLE_RUNTIME_ACCESS,
        length, entry);
}

/*
 * Limine (10.x) ignores the Boot Loader Interface LoaderEntryOneShot variable,
 * so the one-shot variable alone never changes which slot boots. The only
 * Limine config is the one BootSlotManager writes on ZONDERQDATA; point its
 * "default_entry:" at the chosen slot (entry 1 = slot A, 2 = slot B) with a
 * single in-place digit write, exactly like the boot_state digits. The kernel
 * restores the safe fallback default once it is running.
 * Returns 1 if at least one config now selects the slot and none failed.
 */
static int find_default_entry_digit(const CHAR8 *data, UINTN length, UINTN *offset) {
    const char key[] = "default_entry:";
    UINTN start = 0;
    int matches = 0;
    while (start < length) {
        UINTN end = start;
        while (end < length && data[end] != '\n' && data[end] != '\r') end++;
        UINTN k = 0;
        while (key[k] && start + k < end && data[start + k] == (CHAR8)key[k]) k++;
        if (key[k] == 0) {
            UINTN v = start + k;
            while (v < end && data[v] == ' ') v++;
            if (v + 1 != end || data[v] < '1' || data[v] > '9') return 0;
            *offset = v;
            matches++;
        }
        start = end;
        while (start < length && (data[start] == '\n' || data[start] == '\r')) start++;
    }
    return matches == 1;
}

/*
 * The single-entry menu (LimineConfigText.cs) boots
 * fslabel(ZONDERQDATA):/boot/slot_${ZQ_SLOT}/ZonderqOS.elf and defines the
 * macro on its own line, "${ZQ_SLOT}=a" or "=b". Finds that one letter.
 */
static int find_slot_macro_char(const CHAR8 *data, UINTN length, UINTN *offset) {
    const char key[] = "${ZQ_SLOT}=";
    UINTN start = 0;
    int matches = 0;
    while (start < length) {
        UINTN end = start;
        while (end < length && data[end] != '\n' && data[end] != '\r') end++;
        UINTN k = 0;
        while (key[k] && start + k < end && data[start + k] == (CHAR8)key[k]) k++;
        if (key[k] == 0) {
            UINTN v = start + k;
            if (v + 1 != end || (data[v] != 'a' && data[v] != 'b')) return 0;
            *offset = v;
            matches++;
        }
        start = end;
        while (start < length && (data[start] == '\n' || data[start] == '\r')) start++;
    }
    return matches == 1;
}

static int select_limine_default(EFI_FILE_HANDLE root, char slot) {
    static CHAR16 *configs[] = {
        L"\\boot\\limine\\limine.conf",
        L"\\boot\\limine.conf",
        L"\\limine.conf",
    };
    if (root == NULL || (slot != 'A' && slot != 'B')) return 0;
    int updated = 0;
    for (UINTN i = 0; i < sizeof(configs) / sizeof(configs[0]); i++) {
        EFI_FILE_HANDLE file = NULL;
        EFI_STATUS status = uefi_call_wrapper(root->Open, 5, root, &file, configs[i],
                                              EFI_FILE_MODE_READ | EFI_FILE_MODE_WRITE, 0);
        if (EFI_ERROR(status) || file == NULL) continue;      /* copy absent */
        CHAR8 data[STATE_LIMIT];
        UINTN length = sizeof(data);
        UINTN pos = 0;
        int ok = 0;
        CHAR8 want = 0;
        status = uefi_call_wrapper(file->Read, 3, file, &length, data);
        if (!EFI_ERROR(status) && length < STATE_LIMIT) {
            if (find_slot_macro_char(data, length, &pos))
                want = slot == 'A' ? 'a' : 'b';          /* single-entry menu */
            else if (find_default_entry_digit(data, length, &pos))
                want = slot == 'A' ? '1' : '2';          /* older per-slot menu */
        }
        if (want != 0) {
            if (data[pos] == want) {
                ok = 1;
            } else {
                UINTN size = 1;
                status = uefi_call_wrapper(file->SetPosition, 2, file, (UINT64)pos);
                if (!EFI_ERROR(status))
                    status = uefi_call_wrapper(file->Write, 3, file, &size, &want);
                if (!EFI_ERROR(status) && size == 1)
                    status = uefi_call_wrapper(file->Flush, 1, file);
                ok = !EFI_ERROR(status) && size == 1;
            }
        }
        uefi_call_wrapper(file->Close, 1, file);
        if (!ok) return 0;
        updated++;
    }
    return updated > 0;
}

static void check_nvram_boot_order(void) {
    UINT16 order[16];
    UINTN bytes = sizeof(order);
    UINT32 attrs = 0;
    EFI_STATUS status = uefi_call_wrapper(RT->GetVariable, 5,
        L"BootOrder", &efi_global_var_guid, &attrs, &bytes, order);
    if (status == EFI_NOT_FOUND || bytes == 0) {
        Print(L"BootGuard: No BootOrder in NVRAM; UEFI fallback path active\r\n");
    }
}

static int file_path_contains_zonderq(EFI_DEVICE_PATH *dp) {
    if (dp == NULL) return 0;
    CHAR16 *text = DevicePathToStr(dp);
    if (text == NULL) return 0;
    int found = 0;
    UINTN len = StrLen(text);
    for (UINTN i = 0; i + 7 <= len; i++) {
        CHAR16 c0 = text[i], c1 = text[i+1], c2 = text[i+2], c3 = text[i+3];
        CHAR16 c4 = text[i+4], c5 = text[i+5], c6 = text[i+6];
        if ((c0 == L'z' || c0 == L'Z') && (c1 == L'o' || c1 == L'O') &&
            (c2 == L'n' || c2 == L'N') && (c3 == L'd' || c3 == L'D') &&
            (c4 == L'e' || c4 == L'E') && (c5 == L'r' || c5 == L'R') &&
            (c6 == L'q' || c6 == L'Q')) {
            found = 1;
            break;
        }
    }
    FreePool(text);
    return found;
}

static EFI_STATUS try_chainload_path(EFI_HANDLE image, EFI_HANDLE device_handle, CHAR16 *efi_path) {
    EFI_DEVICE_PATH *path = FileDevicePath(device_handle, efi_path);
    if (path == NULL) return EFI_OUT_OF_RESOURCES;
    EFI_HANDLE child = NULL;
    EFI_STATUS status = uefi_call_wrapper(BS->LoadImage, 6, FALSE, image, path,
                                          NULL, 0, &child);
    if (!EFI_ERROR(status))
        status = uefi_call_wrapper(BS->StartImage, 3, child, NULL, NULL);
    FreePool(path);
    return status;
}

static EFI_STATUS chainload_limine(EFI_HANDLE image) {
    EFI_LOADED_IMAGE_PROTOCOL *loaded = NULL;
    EFI_STATUS status = uefi_call_wrapper(
        BS->HandleProtocol, 3, image, &gEfiLoadedImageProtocolGuid,
        (VOID**)&loaded);
    if (EFI_ERROR(status) || loaded == NULL) return EFI_NOT_FOUND;

    int prefer_vendor = file_path_contains_zonderq(loaded->FilePath);
    CHAR16 *first = prefer_vendor ? LIMINE_VENDOR_EFI_PATH : LIMINE_EFI_PATH;
    CHAR16 *second = prefer_vendor ? LIMINE_EFI_PATH : LIMINE_VENDOR_EFI_PATH;

    status = try_chainload_path(image, loaded->DeviceHandle, first);
    if (status == EFI_NOT_FOUND) {
        status = try_chainload_path(image, loaded->DeviceHandle, second);
    }
    return status;
}

EFI_STATUS efi_main(EFI_HANDLE image, EFI_SYSTEM_TABLE *system_table) {
    InitializeLib(image, system_table);
    Print(L"ZonderqOS EFI BootGuard: pre-kernel A/B selector\r\n");
    check_nvram_boot_order();

    EFI_FILE_HANDLE file = NULL, volume_root = NULL;
    int read_only = 0;
    EFI_STATUS status = open_state(&file, &volume_root, &read_only);
    if (!EFI_ERROR(status) && file != NULL && volume_root != NULL) {
        CHAR8 data[STATE_LIMIT];
        UINTN length = sizeof(data);
        status = uefi_call_wrapper(file->Read, 3, file, &length, data);
        zq_boot_state state = {0,0,0,0,0,0};
        char chosen = 0;
        int dirty = 0;
        int pending_valid = 1;
        int fallback_valid = 1;
        int simulate_nvram_fail = 0;
        char sim_flag = '0';
        if (!EFI_ERROR(status) && length < STATE_LIMIT &&
            read_char_field(data, length, "BOOTGUARD_SIMULATE_NVRAM_FAIL", &sim_flag) &&
            sim_flag == '1') {
            simulate_nvram_fail = 1;
        }
        int valid = !EFI_ERROR(status) && length < STATE_LIMIT &&
            read_state(data,length,&state);
        if (valid && state.enabled) {
            /*
             * Candidate may be corrupt before any C# code starts. Only select
             * a slot after inspecting its real on-disk ELF structure.
             *
             * When pending is broken, force the normal policy into fallback
             * mode without consuming three unnecessary boot attempts.
             * Write BOOTGUARD_FALLBACK=1 so the previous kernel restores the
             * matching shared /system and /usr payload at early boot.
             */
            if (state.pending) {
                fallback_valid = slot_has_valid_elf(volume_root, state.fallback);
                if (!fallback_valid) {
                    Print(L"BootGuard: fallback image invalid or missing; refusing chainload\r\n");
                    clear_one_shot();
                    uefi_call_wrapper(file->Close, 1, file);
                    uefi_call_wrapper(volume_root->Close, 1, volume_root);
                    return EFI_LOAD_ERROR;
                }
                pending_valid = slot_has_valid_elf(volume_root, state.pending);
                if (!pending_valid)
                    Print(L"BootGuard: corrupt pending ELF; switching directly to fallback\r\n");
            } else if (!slot_has_valid_elf(volume_root, state.active)) {
                Print(L"BootGuard: active image invalid; refusing chainload\r\n");
                clear_one_shot();
                uefi_call_wrapper(file->Close, 1, file);
                uefi_call_wrapper(volume_root->Close, 1, volume_root);
                return EFI_LOAD_ERROR;
            }
        }

        if (valid && zq_boot_decide_with_images(&state, pending_valid,
                                                fallback_valid, &chosen, &dirty)) {
            int durable = 1;
            if (dirty) {
                if (read_only) {
                    durable = 0;
                } else if (state.recovery_requested) {
                    durable = write_digit(file,data,length,
                                          "BOOTGUARD_FALLBACK",'1');
                } else {
                    durable = write_digit(file,data,length,
                                          "BOOT_ATTEMPTS", (char)('0'+state.attempts));
                }
            }
            if (durable) {
                status = configure_one_shot(chosen, simulate_nvram_fail);
                if (EFI_ERROR(status)) {
                    clear_one_shot();
                    Print(L"BootGuard: NVRAM/variable write rejected; Limine safe default\r\n");
                } else if (!read_only && !select_limine_default(volume_root, chosen)) {
                    Print(L"BootGuard: limine.conf boot slot not updated; Limine safe default\r\n");
                } else {
                    Print(L"BootGuard: choosing slot %c (attempts=%d)\r\n",
                          chosen, state.attempts);
                }
            } else {
                clear_one_shot();
                if (read_only)
                    Print(L"BootGuard: boot state read-only; Limine safe default\r\n");
                else
                    Print(L"BootGuard: state write failed; Limine safe default\r\n");
            }
        } else {
            clear_one_shot();
            Print(L"BootGuard: invalid or disabled state; Limine safe default\r\n");
        }
        uefi_call_wrapper(file->Close, 1, file);
        uefi_call_wrapper(volume_root->Close, 1, volume_root);
    } else {
        clear_one_shot();
        if (status == EFI_SECURITY_VIOLATION) {
            // Never launch a bootloader that resolves fslabel(ZONDERQDATA)
            // ambiguously. Return to the firmware's own recovery choices.
            Print(L"BootGuard: duplicate ZONDERQDATA labels; refusing chainload\r\n");
            return EFI_SECURITY_VIOLATION;
        }
        Print(L"BootGuard: no unique armed ZONDERQDATA; Limine default\r\n");
    }

    status = chainload_limine(image);
    if (EFI_ERROR(status))
        clear_one_shot();
    Print(L"BootGuard: LIMINE.EFI exited, status=%r\r\n", status);
    return status;
}
