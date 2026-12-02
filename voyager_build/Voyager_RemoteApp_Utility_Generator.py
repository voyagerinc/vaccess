import tkinter as tk
from tkinter import ttk, filedialog, messagebox
import json, os, re, subprocess, sys

APP_TITLE = 'Voyager RemoteApp Utility Generator'

class App:
    def __init__(self, root):
        self.root=root
        root.title(APP_TITLE)
        root.geometry('1020x760')
        root.minsize(900,650)
        self.apps=[]
        self.vars={}
        self._build()
        self.add_app()

    def _build(self):
        outer=ttk.Frame(self.root,padding=12); outer.pack(fill='both',expand=True)
        ttk.Label(outer,text=APP_TITLE,font=('Segoe UI',18,'bold')).pack(anchor='w')
        ttk.Label(outer,text='Create a deployment package with multiple RemoteApp RDP files and desktop shortcuts.',foreground='#555').pack(anchor='w',pady=(0,10))
        conn=ttk.LabelFrame(outer,text='Server Connection',padding=10); conn.pack(fill='x')
        self.server=tk.StringVar(); self.port=tk.StringVar(value='3389'); self.username=tk.StringVar(); self.profile_name=tk.StringVar(value='RemoteApp Profile')
        self._field(conn,'Server IP / Hostname',self.server,0,0,wide=32)
        self._field(conn,'RDP Port',self.port,0,2,wide=10)
        self._field(conn,'Username (optional)',self.username,1,0,wide=32)
        self._field(conn,'Package Name',self.profile_name,1,2,wide=24)
        res=ttk.LabelFrame(outer,text='Remote Resources (defaults enabled)',padding=8); res.pack(fill='x',pady=8)
        self.resource_vars={}
        resource_defs=[('redirectdrives','Drives'),('redirectclipboard','Clipboard'),('redirectprinters','Printers'),('redirectcomports','COM/LPT Ports'),('redirectsmartcards','Smart Cards'),('audiocapturemode','Microphone'),('usbdevicestoredirect','USB Devices'),('devicestoredirect','Devices')]
        for i,(key,label) in enumerate(resource_defs):
            v=tk.BooleanVar(value=True); self.resource_vars[key]=v
            ttk.Checkbutton(res,text=label,variable=v).grid(row=i//4,column=i%4,sticky='w',padx=10,pady=3)
        ttk.Label(res,text='Note: redirection support may be limited by Windows client/server policies.',foreground='#555').grid(row=2,column=0,columnspan=4,sticky='w',pady=(5,0))
        appsbox=ttk.LabelFrame(outer,text='Applications',padding=8); appsbox.pack(fill='both',expand=True,pady=8)
        toolbar=ttk.Frame(appsbox); toolbar.pack(fill='x')
        ttk.Button(toolbar,text='+ Add Application',command=self.add_app).pack(side='left')
        ttk.Button(toolbar,text='Remove Selected',command=self.remove_app).pack(side='left',padx=6)
        self.tree=ttk.Treeview(appsbox,columns=('display','remote','program','workdir','args'),show='headings',height=5,selectmode='browse')
        for col,title,width in [('display','Display Name',130),('remote','RemoteApp Alias',130),('program','Remote Program Path',300),('workdir','Working Directory',190),('args','Arguments',140)]:
            self.tree.heading(col,text=title); self.tree.column(col,width=width)
        self.tree.pack(fill='x',pady=6)
        edit=ttk.LabelFrame(appsbox,text='Application Editor',padding=8); edit.pack(fill='x')
        self.app_name=tk.StringVar(); self.remote_alias=tk.StringVar(); self.program=tk.StringVar(); self.workdir=tk.StringVar(); self.args=tk.StringVar(); self.icon=tk.StringVar()
        self._field(edit,'Display Name',self.app_name,0,0,wide=22)
        self._field(edit,'RemoteApp Alias',self.remote_alias,0,2,wide=22)
        self._field(edit,'Program Path on Server',self.program,1,0,wide=42)
        ttk.Button(edit,text='Browse local file (path helper)',command=self.browse_program).grid(row=1,column=4,padx=5)
        self._field(edit,'Working Directory',self.workdir,2,0,wide=42)
        self._field(edit,'Arguments',self.args,2,2,wide=22)
        self._field(edit,'Icon (.ico) optional',self.icon,3,0,wide=42)
        ttk.Button(edit,text='Browse Icon',command=self.browse_icon).grid(row=3,column=4,padx=5)
        ttk.Button(edit,text='Add / Update Application in List',command=self.commit_app).grid(row=4,column=0,columnspan=5,sticky='ew',pady=(8,0))
        self.tree.bind('<<TreeviewSelect>>',self.select_app)
        bottom=ttk.Frame(outer); bottom.pack(fill='x',pady=4)
        ttk.Button(bottom,text='Save Profile',command=self.save_profile).pack(side='left')
        ttk.Button(bottom,text='Load Profile',command=self.load_profile).pack(side='left',padx=6)
        ttk.Button(bottom,text='Generate Deployment Package',command=self.generate).pack(side='right')
        self.status=tk.StringVar(value='Ready. Add applications, then generate your package.')
        ttk.Label(outer,textvariable=self.status,foreground='#245a24').pack(anchor='w',pady=(6,0))

    def _field(self,parent,label,var,row,col,wide=24):
        ttk.Label(parent,text=label).grid(row=row,column=col,sticky='w',padx=5,pady=3)
        ttk.Entry(parent,textvariable=var,width=wide).grid(row=row,column=col+1,sticky='w',padx=5,pady=3)

    def add_app(self):
        self.app_name.set(''); self.remote_alias.set(''); self.program.set(''); self.workdir.set(''); self.args.set(''); self.icon.set('')
        self.status.set('Enter application details and click Add / Update Application in List.')

    def browse_program(self):
        p=filedialog.askopenfilename(title='Select executable (path helper only)')
        if p: self.program.set(p)

    def browse_icon(self):
        p=filedialog.askopenfilename(filetypes=[('Icon files','*.ico'),('All files','*.*')])
        if p: self.icon.set(p)

    def commit_app(self):
        name=self.app_name.get().strip(); alias=self.remote_alias.get().strip(); prog=self.program.get().strip()
        if not name or not alias or not prog:
            messagebox.showwarning('Required fields','Display Name, RemoteApp Alias and Program Path are required.'); return
        data={'display':name,'remote':alias,'program':prog,'workdir':self.workdir.get().strip(),'args':self.args.get().strip(),'icon':self.icon.get().strip()}
        sel=self.tree.selection()
        if sel:
            idx=int(sel[0]); self.apps[idx]=data; self.tree.item(sel[0],values=(name,alias,prog,data['workdir'],data['args']))
        else:
            self.apps.append(data); self.tree.insert('', 'end', iid=str(len(self.apps)-1), values=(name,alias,prog,data['workdir'],data['args']))
        self.tree.selection_remove(self.tree.selection()); self.status.set(f'{name} saved in application list.')
        self.add_app()

    def select_app(self,event=None):
        sel=self.tree.selection()
        if not sel:return
        d=self.apps[int(sel[0])]
        for var,key in [(self.app_name,'display'),(self.remote_alias,'remote'),(self.program,'program'),(self.workdir,'workdir'),(self.args,'args'),(self.icon,'icon')]: var.set(d.get(key,''))

    def remove_app(self):
        sel=self.tree.selection()
        if not sel:return
        idx=int(sel[0]); self.apps.pop(idx); self.tree.delete(sel[0])
        for item in self.tree.get_children(): self.tree.delete(item)
        for i,d in enumerate(self.apps): self.tree.insert('', 'end',iid=str(i),values=(d['display'],d['remote'],d['program'],d['workdir'],d['args']))
        self.add_app()

    def profile_data(self):
        return {'server':self.server.get(),'port':self.port.get(),'username':self.username.get(),'package_name':self.profile_name.get(),'resources':{k:v.get() for k,v in self.resource_vars.items()},'applications':self.apps}
    def save_profile(self):
        p=filedialog.asksaveasfilename(defaultextension='.json',filetypes=[('JSON Profile','*.json')])
        if p:
            with open(p,'w',encoding='utf-8') as f: json.dump(self.profile_data(),f,indent=2)
            self.status.set('Profile saved: '+p)
    def load_profile(self):
        p=filedialog.askopenfilename(filetypes=[('JSON Profile','*.json')])
        if not p:return
        try:
            d=json.load(open(p,encoding='utf-8')); self.server.set(d.get('server','')); self.port.set(d.get('port','3389')); self.username.set(d.get('username','')); self.profile_name.set(d.get('package_name','Profile'))
            for k,v in d.get('resources',{}).items():
                if k in self.resource_vars:self.resource_vars[k].set(v)
            self.apps=d.get('applications',[])
            for item in self.tree.get_children():self.tree.delete(item)
            for i,a in enumerate(self.apps):self.tree.insert('', 'end',iid=str(i),values=(a.get('display'),a.get('remote'),a.get('program'),a.get('workdir'),a.get('args')))
            self.status.set('Profile loaded.')
        except Exception as e: messagebox.showerror('Load profile failed',str(e))

    def generate(self):
        server=self.server.get().strip(); port=self.port.get().strip()
        if not server or not port:messagebox.showwarning('Server details','Enter server and port.');return
        if not self.apps:messagebox.showwarning('Applications','Add at least one application.');return
        out=filedialog.askdirectory(title='Choose output folder for deployment package')
        if not out:return
        package=re.sub(r'[^A-Za-z0-9_-]+','_',self.profile_name.get().strip() or 'RemoteApp_Package')
        folder=os.path.join(out,package); os.makedirs(folder,exist_ok=True)
        iconfolder=os.path.join(folder,'Icons');os.makedirs(iconfolder,exist_ok=True)
        for a in self.apps:
            safe=re.sub(r'[^A-Za-z0-9_-]+','_',a['display']) or 'App'
            rdp=os.path.join(folder,safe+'.rdp')
            alias=a['remote'].strip().lstrip('|')
            lines=['screen mode id:i:2','use multimon:i:0','session bpp:i:32','prompt for credentials:i:1',f'full address:s:{server}:{port}',
                   'remoteapplicationmode:i:1',f'remoteapplicationprogram:s:||{alias}',f'remoteapplicationname:s:{a["display"]}',f'remoteapplicationcmdline:s:{a.get("args","")}',
                   'remoteapplicationexpandcmdline:i:1','remoteapplicationexpandworkingdir:i:1',
                   'alternate shell:s:rdpinit.exe','disableremoteappcapscheck:i:1','allow font smoothing:i:1','promptcredentialonce:i:1']
            if a.get('workdir'):lines.append(f'remoteapplicationworkingdir:s:{a["workdir"]}')
            if self.username.get().strip():lines.append(f'username:s:{self.username.get().strip()}')
            for k,v in self.resource_vars.items():
                if k=='redirectdrives':
                    lines.append(f'redirectdrives:i:{1 if v.get() else 0}')
                    lines.append(f'drivestoredirect:s:{"*" if v.get() else ""}')
                elif k=='audiocapturemode': lines.append(f'audiocapturemode:i:{1 if v.get() else 0}')
                elif k=='usbdevicestoredirect':lines.append(f'usbdevicestoredirect:s:{"*" if v.get() else ""}')
                elif k=='devicestoredirect':lines.append(f'devicestoredirect:s:{"*" if v.get() else ""}')
                else: lines.append(f'{k}:i:{1 if v.get() else 0}')
            lines += ['audiomode:i:0','compression:i:1','authentication level:i:2','autoreconnection enabled:i:1','redirectwebauthn:i:1','']
            # mstsc expects UTF-16 LE with BOM and CRLF line endings
            with open(rdp,'w',encoding='utf-16',newline='\r\n') as f:f.write('\n'.join(lines))
            iconpath=''
            if a.get('icon') and os.path.isfile(a['icon']):
                iconpath=os.path.join(iconfolder,safe+'.ico'); import shutil; shutil.copy2(a['icon'],iconpath)
            # shortcut creation script, run on each user's PC
            shortcut_script=os.path.join(folder,'Create_Desktop_Shortcuts.ps1')
            # append per app data into manifest for deployment script
        manifest=[]
        for a in self.apps:
            safe=re.sub(r'[^A-Za-z0-9_-]+','_',a['display']) or 'App'
            manifest.append({'name':a['display'],'rdp':safe+'.rdp','icon':safe+'.ico' if a.get('icon') and os.path.isfile(a['icon']) else ''})
        with open(os.path.join(folder,'shortcuts_manifest.json'),'w',encoding='utf-8') as f:json.dump(manifest,f,indent=2)
        # Server-side registration: publishes each alias in TSAppAllowList so "||alias" resolves on the server
        def regstr(s): return s.replace('\\','\\\\').replace('"','\\"')
        base_key=r'HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Terminal Server\TSAppAllowList'
        reg=['Windows Registry Editor Version 5.00','',f'[{base_key}]','"fDisabledAllowList"=dword:00000000','']
        for a in self.apps:
            alias=a['remote'].strip().lstrip('|')
            prog=os.path.normpath(a['program'])
            reg+=[f'[{base_key}\\Applications\\{alias}]',f'"Name"="{regstr(a["display"])}"',f'"Path"="{regstr(prog)}"',
                  f'"IconPath"="{regstr(prog)}"','"IconIndex"=dword:00000000','"ShowInTSWA"=dword:00000001',
                  '"CommandLineSetting"=dword:00000001','"RequiredCommandLine"=""','']
        serverfolder=os.path.join(folder,'Server_Setup');os.makedirs(serverfolder,exist_ok=True)
        with open(os.path.join(serverfolder,'Publish_RemoteApps_On_Server.reg'),'w',encoding='utf-16',newline='\r\n') as f:f.write('\n'.join(reg))
        ps=r'''$ErrorActionPreference = 'Stop'
$base = Split-Path -Parent $MyInvocation.MyCommand.Path
$manifest = Get-Content (Join-Path $base 'shortcuts_manifest.json') -Raw | ConvertFrom-Json
$desktop = [Environment]::GetFolderPath('Desktop')
$wsh = New-Object -ComObject WScript.Shell
foreach ($app in $manifest) {
  $rdp = Join-Path $base $app.rdp
  $shortcut = $wsh.CreateShortcut((Join-Path $desktop ($app.name + '.lnk')))
  $shortcut.TargetPath = "$env:SystemRoot\System32\mstsc.exe"
  $shortcut.Arguments = "`"$rdp`""
  $shortcut.WorkingDirectory = $base
  if ($app.icon) { $shortcut.IconLocation = (Join-Path (Join-Path $base 'Icons') $app.icon) }
  $shortcut.Save()
}
Write-Host 'Desktop shortcuts created.'
'''
        with open(os.path.join(folder,'Create_Desktop_Shortcuts.ps1'),'w',encoding='utf-8') as f:f.write(ps)
        bat='''@echo off\nPowerShell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Create_Desktop_Shortcuts.ps1"\necho.\necho Shortcuts created on this user's Desktop.\npause\n'''
        with open(os.path.join(folder,'Deploy_To_User_Desktop.bat'),'w',encoding='utf-8') as f:f.write(bat)
        readme='''Voyager RemoteApp Deployment Package\n\n0. ON THE SERVER (once, as Administrator): double-click Server_Setup\\Publish_RemoteApps_On_Server.reg\n   (not needed if the apps are already published via RD Session Host / RemoteApp Manager with the same aliases).\n   Remote Desktop must be enabled on the server and the user must be allowed to log on via RDP.\n1. Copy this entire folder to each user's PC or a shared location accessible to the user.\n2. Run Deploy_To_User_Desktop.bat on the user's PC to create shortcuts on their desktop.\n3. The shortcuts launch the corresponding RDP files using Remote Desktop.\n4. Keep the RDP files in this folder; shortcuts point to them.\n\nIf the package is stored on a shared path, ensure users have read access.\n'''
        with open(os.path.join(folder,'README_DEPLOY.txt'),'w',encoding='utf-8') as f:f.write(readme)
        messagebox.showinfo('Package generated', f"Deployment package created:\n{folder}\n\nRun Deploy_To_User_Desktop.bat on each user's PC.")
        self.status.set('Package generated: '+folder)

if __name__=='__main__':
    root=tk.Tk(); App(root); root.mainloop()
