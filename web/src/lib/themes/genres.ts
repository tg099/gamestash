// Loads one CSS file per genre theme. A module of its own so the files come after app.css and
// genre.css: an inline import.meta.glob would be hoisted above every other import.
import.meta.glob('./genres/*.css', { eager: true });
