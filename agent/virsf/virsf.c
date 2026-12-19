/*
 * VIRSF - Virarth's shared folder for MS-DOS and Windows 3.1: a DOS network redirector that maps the host's
 * shared folder to a drive letter.
 *
 * Based on EtherDFS - a network drive for DOS running over raw ethernet
 * http://etherdfs.sourceforge.net (trunk after v0.8.3)
 *
 * Virarth's changes: requests go to the host through the virarth-rpc device instead of a packet driver.
 *
 * Copyright (C) 2017-2023 Mateusz Viste
 * Copyright (C) 2026 Virarth contributors
 *
 * Permission is hereby granted, free of charge, to any person obtaining a
 * copy of this software and associated documentation files (the "Software"),
 * to deal in the Software without restriction, including without limitation
 * the rights to use, copy, modify, merge, publish, distribute, sublicense,
 * and/or sell copies of the Software, and to permit persons to whom the
 * Software is furnished to do so, subject to the following conditions:
 *
 * The above copyright notice and this permission notice shall be included in
 * all copies or substantial portions of the Software.
 *
 * THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
 * IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
 * FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
 * AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
 * LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
 * FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
 * DEALINGS IN THE SOFTWARE.
 */

#include <i86.h>
#include "chint.h"
#include "version.h"

/* 0, 1 or 2 */
#define DEBUGLEVEL 0

/* 60 bytes of (EtherDFS) headers, then up to 4096 bytes of file data */
#define FRAMESIZE (60 + 4096 + 8)

/* virarth-rpc (hw/misc/virarth-rpc.c) */
#define RPC_CMD  0x5F0   /* W: 0 = reset, 1 = send the request */
#define RPC_STAT 0x5F1   /* R: 0 idle, 1 host busy, 2 answer ready, 3 no host; FFh: no device */
#define RPC_DATA 0x5F2   /* RW16: request length, then the request; answer length, then the answer */

/* HELLO: code page out, local time + flags (1 = shared folder) back. POLL: AX=1 = shut down. BYE: flushed. */
#define AL_HELLO 0xF0
#define AL_POLL  0xF1
#define AL_BYE   0xF2

#include "dosstruc.h"
#include "globals.h"

#ifndef NULL
  #define NULL (void *)0
#endif

/* all the resident code goes to segment 'BEGTEXT' */
#pragma code_seg(BEGTEXT, CODE)


static void copybytes(void far *d, void far *s, unsigned int l) {
  while (l != 0) {
    l--;
    *(unsigned char far *)d = *(unsigned char far *)s;
    d = (unsigned char far *)d + 1;
    s = (unsigned char far *)s + 1;
  }
}

static unsigned short mystrlen(void far *s) {
  unsigned short res = 0;
  while (*(unsigned char far *)s != 0) {
    res++;
    s = ((unsigned char far *)s) + 1;
  }
  return(res);
}

/* -1 if s contains a wildcard, else its length */
static int len_if_no_wildcards(char far *s) {
  int r = 0;
  for (;;) {
    switch (*s) {
      case 0: return(r);
      case '?':
      case '*': return(-1);
    }
    r++;
    s++;
  }
}


#define DRIVETONUM(x) (((x) >= 'a') && ((x) <= 'z')?x-'a':x-'A')


/* INT 2Fh AH=11h subfunctions (AL) */
enum AL_SUBFUNCTIONS {
  AL_INSTALLCHK = 0x00,
  AL_RMDIR      = 0x01,
  AL_MKDIR      = 0x03,
  AL_CHDIR      = 0x05,
  AL_CLSFIL     = 0x06,
  AL_CMMTFIL    = 0x07,
  AL_READFIL    = 0x08,
  AL_WRITEFIL   = 0x09,
  AL_LOCKFIL    = 0x0A,
  AL_UNLOCKFIL  = 0x0B,
  AL_DISKSPACE  = 0x0C,
  AL_SETATTR    = 0x0E,
  AL_GETATTR    = 0x0F,
  AL_RENAME     = 0x11,
  AL_DELETE     = 0x13,
  AL_OPEN       = 0x16,
  AL_CREATE     = 0x17,
  AL_FINDFIRST  = 0x1B,
  AL_FINDNEXT   = 0x1C,
  AL_SKFMEND    = 0x21,
  AL_UNKNOWN_2D = 0x2D,
  AL_SPOPNFIL   = 0x2E,
  AL_UNKNOWN    = 0xFF
};

static unsigned char supportedfunctions[0x2F] = {
  AL_INSTALLCHK,  /* 0x00 */
  AL_RMDIR,       /* 0x01 */
  AL_UNKNOWN,     /* 0x02 */
  AL_MKDIR,       /* 0x03 */
  AL_UNKNOWN,     /* 0x04 */
  AL_CHDIR,       /* 0x05 */
  AL_CLSFIL,      /* 0x06 */
  AL_CMMTFIL,     /* 0x07 */
  AL_READFIL,     /* 0x08 */
  AL_WRITEFIL,    /* 0x09 */
  AL_LOCKFIL,     /* 0x0A */
  AL_UNLOCKFIL,   /* 0x0B */
  AL_DISKSPACE,   /* 0x0C */
  AL_UNKNOWN,     /* 0x0D */
  AL_SETATTR,     /* 0x0E */
  AL_GETATTR,     /* 0x0F */
  AL_UNKNOWN,     /* 0x10 */
  AL_RENAME,      /* 0x11 */
  AL_UNKNOWN,     /* 0x12 */
  AL_DELETE,      /* 0x13 */
  AL_UNKNOWN,     /* 0x14 */
  AL_UNKNOWN,     /* 0x15 */
  AL_OPEN,        /* 0x16 */
  AL_CREATE,      /* 0x17 */
  AL_UNKNOWN,     /* 0x18 */
  AL_UNKNOWN,     /* 0x19 */
  AL_UNKNOWN,     /* 0x1A */
  AL_FINDFIRST,   /* 0x1B */
  AL_FINDNEXT,    /* 0x1C */
  AL_UNKNOWN,     /* 0x1D */
  AL_UNKNOWN,     /* 0x1E */
  AL_UNKNOWN,     /* 0x1F */
  AL_UNKNOWN,     /* 0x20 */
  AL_SKFMEND,     /* 0x21 */
  AL_UNKNOWN,     /* 0x22 */
  AL_UNKNOWN,     /* 0x23 */
  AL_UNKNOWN,     /* 0x24 */
  AL_UNKNOWN,     /* 0x25 */
  AL_UNKNOWN,     /* 0x26 */
  AL_UNKNOWN,     /* 0x27 */
  AL_UNKNOWN,     /* 0x28 */
  AL_UNKNOWN,     /* 0x29 */
  AL_UNKNOWN,     /* 0x2A */
  AL_UNKNOWN,     /* 0x2B */
  AL_UNKNOWN,     /* 0x2C */
  AL_UNKNOWN_2D,  /* 0x2D */
  AL_SPOPNFIL     /* 0x2E */
};

/* answer data lands at offset 60, AX at 58; returns the data length, or 0xFFFF (no host, ~2 s timeout) */
static unsigned short sendquery(unsigned char query, unsigned char drive, unsigned short bufflen, unsigned char **replyptr, unsigned short **replyax) {
  static unsigned char seq;
  unsigned short len, words, ticks = 0;
  unsigned char volatile status = 0; /* not "st": an FPU register name in inline asm */
  unsigned char t;
  unsigned short p = (unsigned short)(glob_pktdrv_sndbuff + 56);
  unsigned char volatile far *rtc = (unsigned char far *)0x46C; /* BIOS tick count, low byte */

  drive = glob_data.ldrv[drive];

  if (bufflen > FRAMESIZE - 60) return(0xFFFFu);
  seq++;
  glob_pktdrv_sndbuff[56] = PROTOVER;
  glob_pktdrv_sndbuff[57] = seq;
  glob_pktdrv_sndbuff[58] = drive;
  glob_pktdrv_sndbuff[59] = query;
  len = bufflen + 4;
  words = (len + 1) >> 1;

  _asm {
    push si
    push cx
    push dx
    mov dx, RPC_CMD
    xor al, al
    out dx, al
    mov dx, RPC_DATA
    mov ax, len
    out dx, ax
    mov si, p
    mov cx, words
    cld
    rep outsw
    mov dx, RPC_CMD
    mov al, 1
    out dx, al
    pop dx
    pop cx
    pop si
  }

  t = *rtc;
  for (;;) {
    _asm {
      push dx
      mov dx, RPC_STAT
      in al, dx
      mov status, al
      pop dx
    }
    if (status == 2) break;
    if (status != 1) return(0xFFFFu);            /* 3: no host; 0/FFh: no request/device */
    if (*rtc != t) {
      t = *rtc;
      if (++ticks > 36) return(0xFFFFu);          /* ~2 seconds */
    }
  }

  _asm {
    push dx
    mov dx, RPC_DATA
    in ax, dx
    mov len, ax
    pop dx
  }
  if ((len < 4) || (len > FRAMESIZE - 56)) return(0xFFFFu);
  words = (len + 1) >> 1;
  _asm {
    push es
    push di
    push cx
    push dx
    push ds
    pop es
    mov di, p
    mov cx, words
    mov dx, RPC_DATA
    cld
    db 0F3h, 6Dh      /* rep insw (Watcom inline asm rejects the mnemonic) */
    pop dx
    pop cx
    pop di
    pop es
  }
  if (glob_pktdrv_sndbuff[57] != seq) return(0xFFFFu);
  *replyptr = glob_pktdrv_sndbuff + 60;
  *replyax = (unsigned short *)(glob_pktdrv_sndbuff + 58);
  return(len - 4);
}


#define SUCCESSFLAG glob_intregs.w.ax = 0; glob_intregs.w.flags &= ~(INTR_CF);
#define FAILFLAG(x) {glob_intregs.w.ax = x; glob_intregs.w.flags |= INTR_CF;}

void process2f(void) {
#if DEBUGLEVEL > 0
  char far *dbg_msg = NULL;
#endif
  short i;
  unsigned char *answer;
  unsigned char *buff;
  unsigned char subfunction;
  unsigned short *ax;
  buff = glob_pktdrv_sndbuff + 60;

#if DEBUGLEVEL > 0
  dbg_xpos &= 511;
  dbg_VGA[dbg_startoffset + dbg_xpos++] = 0x4e00 | ' ';
  dbg_VGA[dbg_startoffset + dbg_xpos++] = 0x4e00 | (dbg_hexc[(glob_intregs.h.al >> 4) & 0xf]);
  dbg_VGA[dbg_startoffset + dbg_xpos++] = 0x4e00 | (dbg_hexc[glob_intregs.h.al & 0xf]);
  dbg_VGA[dbg_startoffset + dbg_xpos++] = 0x4e00 | ' ';
#endif

  subfunction = glob_intregs.h.al;

  SUCCESSFLAG;

  switch (subfunction) {
    case AL_RMDIR:
      /* like MKDIR, but not the current directory */
      for (i = 0; glob_sdaptr->fn1[i] != 0; i++) {
        if (glob_sdaptr->fn1[i] != glob_sdaptr->drive_cdsptr[i]) goto proceedasmkdir;
      }
      FAILFLAG(16);
      break;
      proceedasmkdir:
    case AL_MKDIR:
      i = mystrlen(glob_sdaptr->fn1);
      if (i < 2) {
        FAILFLAG(3);
        break;
      }
      i -= 2;
      copybytes(buff, glob_sdaptr->fn1 + 2, i);
      if (sendquery(subfunction, glob_reqdrv, i, &answer, &ax) == 0) {
        glob_intregs.w.ax = *ax;
        if (*ax != 0) glob_intregs.w.flags |= INTR_CF;
      } else {
        FAILFLAG(2);
      }
      break;
    case AL_CHDIR:
      /* only validates the directory; DOS updates the CDS itself */
      i = mystrlen(glob_sdaptr->fn1);
      if (i < 2) {
        FAILFLAG(3);
        break;
      }
      i -= 2;
      copybytes(buff, glob_sdaptr->fn1 + 2, i);
      if (sendquery(AL_CHDIR, glob_reqdrv, i, &answer, &ax) == 0) {
        glob_intregs.w.ax = *ax;
        if (*ax != 0) glob_intregs.w.flags |= INTR_CF;
      } else {
        FAILFLAG(3);
      }
      break;
    case AL_CLSFIL:
      /* the redirector decrements the handle count (DOS incremented it on open) */
      {
      struct sftstruct far *sftptr = MK_FP(glob_intregs.x.es, glob_intregs.x.di);
      if (sftptr->handle_count > 0) sftptr->handle_count--;
      ((unsigned short *)buff)[0] = sftptr->start_sector;
      if (sendquery(AL_CLSFIL, glob_reqdrv, 2, &answer, &ax) == 0) {
        if (*ax != 0) FAILFLAG(*ax);
      }
      }
      break;
    case AL_CMMTFIL:
      break;
    case AL_READFIL:
      {
      struct sftstruct far *sftptr = MK_FP(glob_intregs.x.es, glob_intregs.x.di);
      unsigned short totreadlen;
      if (sftptr->open_mode & 1) {
        FAILFLAG(5);
        break;
      }
      if (glob_intregs.x.cx == 0) break;
      totreadlen = 0;
      for (;;) {
        int chunklen, len;
        if ((glob_intregs.x.cx - totreadlen) < (FRAMESIZE - 60)) {
          chunklen = glob_intregs.x.cx - totreadlen;
        } else {
          chunklen = FRAMESIZE - 60;
        }
        /* OOOOSSLL: offset, start sector, length */
        ((unsigned long *)buff)[0] = sftptr->file_pos + totreadlen;
        ((unsigned short *)buff)[2] = sftptr->start_sector;
        ((unsigned short *)buff)[3] = chunklen;
        len = sendquery(AL_READFIL, glob_reqdrv, 8, &answer, &ax);
        if (len == 0xFFFFu) {
          FAILFLAG(2);
          break;
        } else if (*ax != 0) {
          FAILFLAG(*ax);
          break;
        } else {
          copybytes(glob_sdaptr->curr_dta + totreadlen, answer, len);
          totreadlen += len;
          if ((len < chunklen) || (totreadlen == glob_intregs.x.cx)) {
            sftptr->file_pos += totreadlen;
            glob_intregs.x.cx = totreadlen;
            break;
          }
        }
      }
      }
      break;
    case AL_WRITEFIL:
      {
      struct sftstruct far *sftptr = MK_FP(glob_intregs.x.es, glob_intregs.x.di);
      unsigned short bytesleft, chunklen, written = 0;
      if ((sftptr->open_mode & 3) == 0) {
        FAILFLAG(5);
        break;
      }
      bytesleft = glob_intregs.x.cx;

      do { /* at least once: a 0-byte write means "truncate" */
        unsigned short len;
        chunklen = bytesleft;
        if (chunklen > FRAMESIZE - 66) chunklen = FRAMESIZE - 66;
        /* OOOOSS: offset, start sector */
        ((unsigned long *)buff)[0] = sftptr->file_pos;
        ((unsigned short *)buff)[2] = sftptr->start_sector;
        copybytes(buff + 6, glob_sdaptr->curr_dta + written, chunklen);
        len = sendquery(AL_WRITEFIL, glob_reqdrv, chunklen + 6, &answer, &ax);
        if (len == 0xFFFFu) {
          FAILFLAG(2);
          break;
        } else if ((*ax != 0) || (len != 2)) {
          FAILFLAG(*ax);
          break;
        } else {
          len = ((unsigned short *)answer)[0];
          written += len;
          bytesleft -= len;
          glob_intregs.x.cx = written;
          sftptr->file_pos += len;
          if (sftptr->file_pos > sftptr->file_size) sftptr->file_size = sftptr->file_pos;
          if (len != chunklen) break;
        }
      } while (bytesleft > 0);
      }
      break;
    case AL_LOCKFIL:
      {
      struct sftstruct far *sftptr = MK_FP(glob_intregs.x.es, glob_intregs.x.di);
      ((unsigned short *)buff)[0] = glob_intregs.x.cx;
      ((unsigned short *)buff)[1] = sftptr->start_sector;
      if (glob_intregs.h.bl > 1) FAILFLAG(2); /* BL: 0 lock, 1 unlock */
      copybytes(buff + 4, MK_FP(glob_intregs.x.ds, glob_intregs.x.dx), glob_intregs.x.cx << 3);
      if (sendquery(AL_LOCKFIL + glob_intregs.h.bl, glob_reqdrv, (glob_intregs.x.cx << 3) + 4, &answer, &ax) != 0) {
        FAILFLAG(2);
      }
      }
      break;
    case AL_UNLOCKFIL:
      /* not used by DOS 4+ */
      FAILFLAG(2);
      break;
    case AL_DISKSPACE:
      if (sendquery(AL_DISKSPACE, glob_reqdrv, 0, &answer, &ax) == 6) {
        glob_intregs.w.ax = *ax; /* sectors per cluster */
        glob_intregs.w.bx = ((unsigned short *)answer)[0]; /* total clusters */
        glob_intregs.w.cx = ((unsigned short *)answer)[1]; /* bytes per sector */
        glob_intregs.w.dx = ((unsigned short *)answer)[2]; /* num of available clusters */
      } else {
        FAILFLAG(2);
      }
      break;
    case AL_SETATTR:
      /* new attributes are the stack word */
      i = mystrlen(glob_sdaptr->fn1);
      if (i < 2) {
        FAILFLAG(2);
        break;
      }
      buff[0] = glob_reqstkword;
      copybytes(buff + 1, glob_sdaptr->fn1 + 2, i - 2);
    #if DEBUGLEVEL > 0
      dbg_VGA[dbg_startoffset + dbg_xpos++] = 0x1000 | dbg_hexc[(glob_reqstkword >> 4) & 15];
      dbg_VGA[dbg_startoffset + dbg_xpos++] = 0x1000 | dbg_hexc[glob_reqstkword & 15];
    #endif
      i = sendquery(AL_SETATTR, glob_reqdrv, i - 1, &answer, &ax);
      if (i != 0) {
        FAILFLAG(2);
      } else if (*ax != 0) {
        FAILFLAG(*ax);
      }
      break;
    case AL_GETATTR:
      i = mystrlen(glob_sdaptr->fn1);
      if (i < 2) {
        FAILFLAG(2);
        break;
      }
      i -= 2;
      copybytes(buff, glob_sdaptr->fn1 + 2, i);
      i = sendquery(AL_GETATTR, glob_reqdrv, i, &answer, &ax);
      if ((unsigned short)i == 0xffffu) {
        FAILFLAG(2);
      } else if ((i != 9) || (*ax != 0)) {
        FAILFLAG(*ax);
      } else {
        /* time/date/size per RBIL (Undocumented DOS only sets AX) */
        glob_intregs.w.cx = ((unsigned short *)answer)[0]; /* time */
        glob_intregs.w.dx = ((unsigned short *)answer)[1]; /* date */
        glob_intregs.w.bx = ((unsigned short *)answer)[3]; /* fsize hi word */
        glob_intregs.w.di = ((unsigned short *)answer)[2]; /* fsize lo word */
        glob_intregs.w.ax = answer[8];                     /* file attribs */
      }
      break;
    case AL_RENAME:
      if (glob_sdaptr->fn1[0] != glob_sdaptr->fn2[0]) {
        FAILFLAG(2);
        break;
      }
      /* LSSS...DDD... */
      i = mystrlen(glob_sdaptr->fn1);
      if (i < 2) {
        FAILFLAG(2);
        break;
      }
      i -= 2;
      buff[0] = i;
      copybytes(buff + 1, glob_sdaptr->fn1 + 2, i);
      i = len_if_no_wildcards(glob_sdaptr->fn2);
      if (i < 2) {
        FAILFLAG(3);
        break;
      }
      i -= 2;
      copybytes(buff + 1 + buff[0], glob_sdaptr->fn2 + 2, i);
      i = sendquery(AL_RENAME, glob_reqdrv, 1 + buff[0] + i, &answer, &ax);
      if (i != 0) {
        FAILFLAG(2);
      } else if (*ax != 0) {
        FAILFLAG(*ax);
      }
      break;
    case AL_DELETE:
    #if DEBUGLEVEL > 0
      dbg_msg = glob_sdaptr->fn1;
    #endif
      i = mystrlen(glob_sdaptr->fn1);
      if (i < 2) {
        FAILFLAG(2);
        break;
      }
      i -= 2;
      copybytes(buff, glob_sdaptr->fn1 + 2, i);
      i = sendquery(AL_DELETE, glob_reqdrv, i, &answer, &ax);
      if ((unsigned short)i == 0xffffu) {
        FAILFLAG(2);
      } else if ((i != 0) || (*ax != 0)) {
        FAILFLAG(*ax);
      }
      break;
    case AL_OPEN:
    case AL_CREATE:
    case AL_SPOPNFIL:
    #if DEBUGLEVEL > 0
      dbg_msg = glob_sdaptr->fn1;
    #endif
      i = len_if_no_wildcards(glob_sdaptr->fn1);
      if (i < 2) {
        FAILFLAG(3);
        break;
      }
      i -= 2;
      /* SSCCMMfff... */
      ((unsigned short *)buff)[0] = glob_reqstkword;
      ((unsigned short *)buff)[1] = glob_sdaptr->spop_act; /* action code (SPOP only) */
      ((unsigned short *)buff)[2] = glob_sdaptr->spop_mode; /* open mode (SPOP only) */
      copybytes(buff + 6, glob_sdaptr->fn1 + 2, i);
      i = sendquery(subfunction, glob_reqdrv, i + 6, &answer, &ax);
      if ((unsigned short)i == 0xffffu) {
        FAILFLAG(2);
      } else if ((i != 25) || (*ax != 0)) {
        FAILFLAG(*ax);
      } else {
        struct sftstruct far *sftptr = MK_FP(glob_intregs.x.es, glob_intregs.x.di);
        if (subfunction == AL_SPOPNFIL) {
          glob_intregs.w.cx = ((unsigned short *)answer)[11];
        }
        if (sftptr->open_mode & 0x8000) { /* FCB open: would need DOS "Set FCB Owner" (not done) */
        #if DEBUGLEVEL > 0
          dbg_VGA[25*80] = 0x1700 | '$';
        #endif
        }
        sftptr->file_attr = answer[0];
        sftptr->dev_info_word = 0x8040 | glob_reqdrv; /* network, unwritten */
        sftptr->dev_drvr_ptr = NULL;
        sftptr->start_sector = ((unsigned short *)answer)[10];
        sftptr->file_time = ((unsigned long *)answer)[3];
        sftptr->file_size = ((unsigned long *)answer)[4];
        sftptr->file_pos = 0;
        sftptr->open_mode &= 0xff00u;
        sftptr->open_mode |= answer[24];
        sftptr->rel_sector = 0xffff;
        sftptr->abs_sector = 0xffff;
        sftptr->dir_sector = 0;
        sftptr->dir_entry_no = 0xff; /* as PHANTOM.C */
        copybytes(sftptr->file_name, answer + 1, 11);
      }
      break;
    case AL_FINDFIRST:
    case AL_FINDNEXT:
      {
      /* FindFirst takes its arguments from the SDA, FindNext from the DTA (RBIL INT 2F/111Bh) */
      struct sdbstruct far *dta;

#if DEBUGLEVEL > 0
      dbg_msg = glob_sdaptr->fn1;
#endif
      if (subfunction == AL_FINDFIRST) {
        dta = (struct sdbstruct far *)(glob_sdaptr->curr_dta);
        buff[0] = glob_sdaptr->srch_attr;
        for (i = 2; glob_sdaptr->fn1[i] != 0; i++) buff[i-1] = glob_sdaptr->fn1[i];
        i--;
      } else {
        dta = MK_FP(glob_intregs.x.es, glob_intregs.x.di);
        ((unsigned short *)buff)[0] = dta->par_clstr;
        ((unsigned short *)buff)[1] = dta->dir_entry;
        buff[4] = dta->srch_attr;
        for (i = 0; i < 11; i++) buff[i+5] = dta->srch_tmpl[i];
        i += 5;
      }
      i = sendquery(subfunction, glob_reqdrv, i, &answer, &ax);
      if (i == 0xffffu) {
        if (subfunction == AL_FINDFIRST) {
          FAILFLAG(2); /* file not found */
        } else {
          FAILFLAG(18); /* no more files */
        }
        break;
      } else if ((*ax != 0) || (i != 24)) {
        FAILFLAG(*ax);
        break;
      }
      copybytes(glob_sdaptr->found_file.fname, answer+1, 11);
      glob_sdaptr->found_file.fattr = answer[0];
      glob_sdaptr->found_file.time_lstupd = ((unsigned short *)answer)[6];
      glob_sdaptr->found_file.date_lstupd = ((unsigned short *)answer)[7];
      glob_sdaptr->found_file.start_clstr = 0;
      glob_sdaptr->found_file.fsize = ((unsigned long *)answer)[4];

      /* the DTA keeps FindNext's state (21 bytes), then the directory entry at 15h */
      if (subfunction == AL_FINDFIRST) {
        dta->drv_lett = glob_reqdrv | 128; /* bit 7: network drive */
        copybytes(dta->srch_tmpl, glob_sdaptr->fcb_fn1, 11);
        dta->srch_attr = glob_sdaptr->srch_attr;
      }
      dta->par_clstr = ((unsigned short *)answer)[10];
      dta->dir_entry = ((unsigned short *)answer)[11];
      copybytes(dta + 0x15, &(glob_sdaptr->found_file), 32);
      }
      break;
    case AL_SKFMEND:
    {
      struct sftstruct far *sftptr = MK_FP(glob_intregs.x.es, glob_intregs.x.di);
      ((unsigned short *)buff)[0] = glob_intregs.x.dx;
      ((unsigned short *)buff)[1] = glob_intregs.x.cx;
      ((unsigned short *)buff)[2] = sftptr->start_sector;
      i = sendquery(AL_SKFMEND, glob_reqdrv, 6, &answer, &ax);
      if (i == 0xffffu) {
        FAILFLAG(2);
      } else if ((*ax != 0) || (i != 4)) {
        FAILFLAG(*ax);
      } else { /* new position in DX:AX */
        glob_intregs.w.ax = ((unsigned short *)answer)[0];
        glob_intregs.w.dx = ((unsigned short *)answer)[1];
      }
      break;
    }
    case AL_UNKNOWN_2D:
      /* MS-DOS 4.01 only, purpose unknown; MSCDEX returns AX=2 too */
      glob_intregs.w.ax = 2;
      break;
  }

#if DEBUGLEVEL > 0
  while ((dbg_msg != NULL) && (*dbg_msg != 0)) dbg_VGA[dbg_startoffset + dbg_xpos++] = 0x4f00 | *(dbg_msg++);
#endif
}

void __interrupt __far inthandler(union INTPACK r) {
  /* signature; updatetsrds patches the "mov ax, 0" below with the resident DS */
  _asm {
    jmp SKIPTSRSIG
    TSRSIG DB 'M','V','e','t'
    SKIPTSRSIG:
    push ax
    mov ax, 0
    mov ds, ax
    /* the caller's stack word at SS:BP+30 (SETATTR's attributes) */
    mov ax, ss:[BP+30]
    mov glob_reqstkword, ax

    pop ax
  }

#if DEBUGLEVEL > 1
  dbg_VGA[dbg_startoffset + dbg_xpos++] = 0x1e00 | (dbg_hexc[(r.h.ah >> 4) & 0xf]);
  dbg_VGA[dbg_startoffset + dbg_xpos++] = 0x1e00 | (dbg_hexc[r.h.ah & 0xf]);
  dbg_VGA[dbg_startoffset + dbg_xpos++] = 0x1e00 | (dbg_hexc[(r.h.al >> 4) & 0xf]);
  dbg_VGA[dbg_startoffset + dbg_xpos++] = 0x1e00 | (dbg_hexc[r.h.al & 0xf]);
  dbg_VGA[dbg_startoffset + dbg_xpos++] = 0;
#endif

  /* Windows starting / ending */
  if (r.w.ax == 0x1605) glob_inwin = 1;
  else if (r.w.ax == 0x1606) glob_inwin = 0;

  if (r.h.ah == glob_multiplexid) {
    if (r.h.al == 0) {
      r.h.al = 0xff;
      r.w.bx = 0x5652;  /* "VR" */
      r.w.cx = 0x7ea;
      return;
    }
    if ((r.h.al == 1) && (r.x.cx == 0x5652)) { /* shared data ptr in BX:CX */
      _asm {
        push ds
        pop glob_reqstkword
      }
      r.w.ax = 0;
      r.w.bx = glob_reqstkword;
      r.w.cx = FP_OFF(&glob_data);
      return;
    }
  }

  if ((r.h.ah != 0x11) || (r.h.al == AL_INSTALLCHK) || (r.h.al > 0x2E) || (supportedfunctions[r.h.al] == AL_UNKNOWN)) goto CHAINTOPREVHANDLER;

#if DEBUGLEVEL > 0
  dbg_VGA[dbg_startoffset + dbg_xpos++] = 0x2e00 | (dbg_hexc[(r.h.al >> 4) & 0xf]);
  dbg_VGA[dbg_startoffset + dbg_xpos++] = 0x2e00 | (dbg_hexc[r.h.al & 0xf]);
  dbg_VGA[dbg_startoffset + dbg_xpos++] = 0;
#endif

  if (((r.h.al >= AL_CLSFIL) && (r.h.al <= AL_UNLOCKFIL)) || (r.h.al == AL_SKFMEND) || (r.h.al == AL_UNKNOWN_2D)) {
  /* SFT at ES:DI; drive in the low 6 bits (> last drive: e.g. named pipes) */
    struct sftstruct far *sft = MK_FP(r.w.es, r.w.di);
    glob_reqdrv = sft->dev_info_word & 0x3F;
  } else {
    switch (r.h.al) {
      case AL_FINDNEXT:
        glob_reqdrv = glob_sdaptr->sdb.drv_lett & 0x1F;
        break;
      case AL_SETATTR:
      case AL_GETATTR:
      case AL_DELETE:
      case AL_OPEN:
      case AL_CREATE:
      case AL_SPOPNFIL:
      case AL_MKDIR:
      case AL_RMDIR:
      case AL_CHDIR:
      case AL_RENAME:
        glob_reqdrv = DRIVETONUM(glob_sdaptr->fn1[0]);
        break;
      default: /* CDS at ES:DI */
        {
        struct cdsstruct far *cds = MK_FP(r.w.es, r.w.di);
        glob_reqdrv = DRIVETONUM(cds->current_path[0]);
      #if DEBUGLEVEL > 0
        dbg_VGA[dbg_startoffset + dbg_xpos++] = 0x6e00 | ('A' + glob_reqdrv);
        dbg_VGA[dbg_startoffset + dbg_xpos++] = 0x6e00 | ':';
      #endif
        }
        break;
    }
  }
  if ((glob_reqdrv > 25) || (glob_data.ldrv[glob_reqdrv] == 0xff)) {
    goto CHAINTOPREVHANDLER;
  }

  /* DOS leaves fcb_fn1 blank for e.g. 'CD ..', so build it from fn1 every time */
  if (r.h.al != AL_DISKSPACE) {
    unsigned short i;
    unsigned char far *path = glob_sdaptr->fn1;

    for (i = 0;; i++) {
      if (glob_sdaptr->fn1[i] == '\\') path = glob_sdaptr->fn1 + i + 1;
      if (glob_sdaptr->fn1[i] == 0) break;
    }

    for (i = 0; i < 11; i++) glob_sdaptr->fcb_fn1[i] = ' ';

    for (i = 0; *path != 0; path++) {
      if (*path == '.') {
        i = 8;
      } else {
        glob_sdaptr->fcb_fn1[i++] = *path;
      }
    }
  }

  /* process2f runs on VIRSF's own stack (SS = DS) */
  copybytes(&glob_intregs, &r, sizeof(union INTPACK));
  _asm {
    cli
    mov glob_oldstack_seg, SS
    mov glob_oldstack_off, SP
    mov ax, ds
    mov ss, ax
    mov sp, DATASEGSZ-2
    sti
  }
  process2f();
  _asm {
    cli
    mov SS, glob_oldstack_seg
    mov SP, glob_oldstack_off
    sti
  }
  copybytes(&r, &glob_intregs, sizeof(union INTPACK));
  return;

  CHAINTOPREVHANDLER:
  _mvchain_intr(MK_FP(glob_data.prev_2f_handler_seg, glob_data.prev_2f_handler_off));
}


/* AX of an argument-less query in glob_hostax, or 0xFFFF. Call on VIRSF's stack (SS = DS): near pointers. */
static unsigned short glob_hostax;
static void askhost(unsigned char query) {
  unsigned char *answer;
  unsigned short *ax;
  glob_hostax = 0xFFFFu;
  if (sendquery(query, 0, 0, &answer, &ax) != 0xFFFFu) glob_hostax = *ax;
}

/* INT 28h (DOS idle): once a second, outside Windows, asks the host whether to shut the VM down */
void __interrupt __far int28handler(union INTPACK r) {
  /* patched by updatetsrds like inthandler */
  _asm {
    jmp SKIPTSRSIG28
    TSRSIG28 DB 'M','V','e','t'
    SKIPTSRSIG28:
    push ax
    mov ax, 0
    mov ds, ax
    pop ax
  }

  if ((glob_inwin == 0) && (glob_in28 == 0) &&
      ((unsigned short)(*(unsigned short far *)MK_FP(0x40, 0x6C) - glob_lastpoll) >= 18)) {
    glob_in28 = 1;
    glob_lastpoll = *(unsigned short far *)MK_FP(0x40, 0x6C);
    /* own stack: no locals may be touched until it is switched back */
    _asm {
      cli
      mov glob_old28_seg, SS
      mov glob_old28_off, SP
      mov ax, ds
      mov ss, ax
      mov sp, DATASEGSZ-2
      sti
    }
    askhost(AL_POLL);
    _asm {
      cli
      mov SS, glob_old28_seg
      mov SP, glob_old28_off
      sti
    }
    if (glob_hostax == 1) {
      _asm {
        mov ah, 0Dh     /* disk reset: flush DOS buffers */
        int 21h
        mov ax, 4A10h   /* SMARTDRV commit cache */
        mov bx, 1
        int 2Fh
      }
      _asm {
        cli
        mov glob_old28_seg, SS
        mov glob_old28_off, SP
        mov ax, ds
        mov ss, ax
        mov sp, DATASEGSZ-2
        sti
      }
      askhost(AL_BYE);
      for (;;) {
        _asm {
          sti
          hlt
        }
      }
    }
    glob_in28 = 0;
  }

  _mvchain_intr(MK_FP(glob_data.prev_28_handler_seg, glob_data.prev_28_handler_off));
}


#pragma code_seg("_TEXT", "CODE");

/* marks the end of the resident code */
void begtextend(void) {
}

#include "install.c"
