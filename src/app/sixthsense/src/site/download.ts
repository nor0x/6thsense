// The download page (download.html, served at /download): the desktop and command-line apps, with live demos.
import { startPage } from './page'
import DownloadButton from './DownloadButton.svelte'
import DownloadList from './DownloadList.svelte'
import FolderDemo from './demos/FolderDemo.svelte'
import SyncDemo from './demos/SyncDemo.svelte'
import SkillsDemo from './demos/SkillsDemo.svelte'
import ConnectDemo from './demos/ConnectDemo.svelte'
import TerminalDemo from './demos/TerminalDemo.svelte'

startPage({
  download: DownloadButton,
  downloads: DownloadList,
  folder: FolderDemo,
  sync: SyncDemo,
  skills: SkillsDemo,
  connect: ConnectDemo,
  terminal: TerminalDemo,
})
