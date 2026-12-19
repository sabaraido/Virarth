/*
 * This file is part of VIRSF, Virarth's shared folder for DOS, based on EtherDFS
 * (http://etherdfs.sourceforge.net, Copyright (C) 2017 Mateusz Viste, MIT license: see LICENSE.TXT).
 *
 * Contains all global variables used by VIRSF. Changed from EtherDFS: no packet driver, one buffer for the
 * request and its answer (VIRSF talks to the host through Virarth's QEMU device virarth-rpc, ports 5F0h-5F3h).
 */

#ifndef GLOBALS_SENTINEL
#define GLOBALS_SENTINEL

/* data segment size: all DATA segments plus the stack at its end (also the transient code's stack, -k) */
#define DATASEGSZ 6656

#if DEBUGLEVEL > 0
static unsigned short dbg_xpos = 0;
static unsigned short far *dbg_VGA = (unsigned short far *)(0xB8000000l);
static unsigned char dbg_hexc[16] = "0123456789ABCDEF";
#define dbg_startoffset 80*16
#endif

/* whenever the tsrshareddata structure changes, offsets below MUST be
 * adjusted (these are required by assembly routines) */
#define GLOB_DATOFF_PREV2FHANDLERSEG 0
#define GLOB_DATOFF_PREV2FHANDLEROFF 2
#define GLOB_DATOFF_PSPSEG 4
static struct tsrshareddata {
/*offs*/
/*  0 */ unsigned short prev_2f_handler_seg; /* seg:off of the previous 2F handler */
/*  2 */ unsigned short prev_2f_handler_off;
/*  4 */ unsigned short pspseg;    /* segment of the program's PSP block */
/*  6 */ unsigned short unused1;   /* (EtherDFS: packet driver handle) */
/*  8 */ unsigned char unused2;    /* (EtherDFS: packet driver interrupt) */

         unsigned char ldrv[26]; /* local to remote drives mappings (0=A:, 1=B, etc */
         unsigned short prev_28_handler_seg; /* previous INT 28h (DOS idle) handler */
         unsigned short prev_28_handler_off;
} glob_data;

/* set between INT 2Fh 1605h/1606h: while Windows runs, VIRAGT16 polls the host instead of INT 28h */
static unsigned char glob_inwin;
static unsigned short glob_lastpoll;
static unsigned char glob_in28;
static unsigned short glob_old28_seg;
static unsigned short glob_old28_off;

/* request, then answer: header at 56..59, data from 60 (EtherDFS layout; Ethernet header 0..55 unused) */
static unsigned char glob_pktdrv_sndbuff[FRAMESIZE];

static unsigned char glob_reqdrv;

static unsigned short glob_reqstkword; /* WORD saved from the stack (used by SETATTR) */
static struct sdastruct far *glob_sdaptr;

static unsigned short glob_oldstack_seg;
static unsigned short glob_oldstack_off;

static unsigned char glob_multiplexid;

static union INTPACK glob_intregs;


#endif
