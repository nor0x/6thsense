// The public website (home.html).
import { startPage } from './page'
import HeroFlow from './demos/HeroFlow.svelte'
import ImportDemo from './demos/ImportDemo.svelte'
import TopicsDemo from './demos/TopicsDemo.svelte'
import AskDemo from './demos/AskDemo.svelte'
import AgentsDemo from './demos/AgentsDemo.svelte'
import ActivityDemo from './demos/ActivityDemo.svelte'

startPage({
  hero: HeroFlow,
  import: ImportDemo,
  topics: TopicsDemo,
  ask: AskDemo,
  agents: AgentsDemo,
  activity: ActivityDemo,
})
