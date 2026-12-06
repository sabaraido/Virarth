; VIRHLT.VXD - ring 0 helpers for the Virarth agent, loaded as a dynamic VxD
; (CreateFile "\\.\...\VIRHLT.VXD") and called through DeviceIoControl:
;
;   VIRHLT_IDLE      Halts the virtual CPU until the next interrupt (timer, keyboard, disk...).
;                      The agent calls it from an idle-priority thread, so QEMU (started with
;                      -icount ...,sleep=on) sleeps on the host while Windows has nothing to do.
;   VIRHLT_BACKDOOR  One call to QEMU's VMware backdoor port (used for the vmmouse absolute
;                      pointer). In: EBX, ECX (command). Out: EAX, EBX, ECX, EDX.
;
; Built with Open Watcom (wasm + wlink "format windows vxd dynamic"); see build.ps1.
; Needs no DDK: the device descriptor block below follows the Windows 98 DDK's VMM.INC.

        .386p

W32_DEVICEIOCONTROL     equ 23h
VIRHLT_IDLE           equ 1           ; dwIoControlCodes the agent sends
VIRHLT_BACKDOOR       equ 2
VMWARE_MAGIC            equ 564D5868h   ; 'VMXh'
VMWARE_PORT             equ 5658h

; DIOCParams fields (offsets from ESI)
dwIoControlCode         equ 12
lpvInBuffer             equ 16
cbInBuffer              equ 20
lpvOutBuffer            equ 24
cbOutBuffer             equ 28

_LTEXT  segment dword public use32 'LCODE'

        public  VIRHLT_DDB
VIRHLT_DDB label dword
        dd      0                       ; DDB_Next
        dw      0400h                   ; DDB_SDK_Version (4.0)
        dw      0                       ; DDB_Req_Device_Number (UNDEFINED_DEVICE_ID)
        db      1                       ; DDB_Dev_Major_Version
        db      0                       ; DDB_Dev_Minor_Version
        dw      0                       ; DDB_Flags
        db      'VIRHLT  '              ; DDB_Name (8 chars, space padded)
        dd      80000000h               ; DDB_Init_Order (UNDEFINED_INIT_ORDER)
        dd      offset Control          ; DDB_Control_Proc
        dd      0                       ; DDB_V86_API_Proc
        dd      0                       ; DDB_PM_API_Proc
        dd      0                       ; DDB_V86_API_CSIP
        dd      0                       ; DDB_PM_API_CSIP
        dd      0                       ; DDB_Reference_Data
        dd      0                       ; DDB_Service_Table_Ptr
        dd      0                       ; DDB_Service_Table_Size
        dd      0                       ; DDB_Win32_Service_Table
        dd      'Prev'                  ; DDB_Prev
        dd      50h                     ; DDB_Size
        dd      'Rsv1'                  ; DDB_Reserved1
        dd      'Rsv2'                  ; DDB_Reserved2
        dd      'Rsv3'                  ; DDB_Reserved3

; VMM control procedure: EAX = system control message.
; For W32_DEVICEIOCONTROL, ESI points to a DIOCParams.
; Every other message (dynamic init/exit, DIOC_OPEN, DIOC_CLOSEHANDLE) just succeeds.
Control proc near
        cmp     eax, W32_DEVICEIOCONTROL
        jne     done
        cmp     dword ptr [esi+dwIoControlCode], VIRHLT_IDLE
        je      idle
        cmp     dword ptr [esi+dwIoControlCode], VIRHLT_BACKDOOR
        je      backdoor
        jmp     done
idle:
        sti
        hlt
        jmp     done
backdoor:
        cmp     dword ptr [esi+cbInBuffer], 8
        jb      done
        cmp     dword ptr [esi+cbOutBuffer], 16
        jb      done
        pushad
        mov     edi, [esi+lpvOutBuffer] ; Win32 buffers are directly addressable at ring 0 on 9x
        mov     eax, [esi+lpvInBuffer]
        mov     ebx, [eax]
        mov     ecx, [eax+4]
        mov     eax, VMWARE_MAGIC
        mov     edx, VMWARE_PORT
        in      eax, dx
        mov     [edi], eax
        mov     [edi+4], ebx
        mov     [edi+8], ecx
        mov     [edi+12], edx
        popad
done:
        xor     eax, eax                ; DeviceIoControl: 0 = success
        clc                             ; control messages: carry clear = success
        ret
Control endp

_LTEXT  ends
        end
