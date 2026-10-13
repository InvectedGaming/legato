import { render } from "preact";
import "./fonts.css";
import "./styles.css";
import { App } from "./App";
import { start } from "./lib/store";

render(<App />, document.getElementById("app")!);
start();
