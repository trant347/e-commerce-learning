import * as React  from 'react';

import './page-header.css';
import './search-box.css';
import './cart-bar.css';
import Login from '../login/login';
import Modal from '../modal/modal';

import { useState, Fragment, useEffect } from "react";


import { Link, useNavigate } from 'react-router-dom';

import UserContext from '../../context/userContext';
import ApplicationBadgeContext from '../../context/applicationBadgeContext';

import { Popup, Menu, Label, Button } from 'semantic-ui-react';

import styled from 'styled-components';

import { NotificationBell } from '../notifications/NotificationBell';
import { useNotifications } from '../../hooks/useNotifications';
import { TaskMasterServices } from '../../api/taskMasterServices';
import { WalletServices } from '../../api/walletServices';
import { useCategoryCatalog } from '../../hooks/useCategoryCatalog';

const StyledNav = styled.nav`
    padding-left: 10%;
    padding-right: 10%;
`;

const StyledCenteredDiv = styled.div`
    display: flex;
    align-items: center;
    width: 20%;
`;

const StyledLinkHovered = styled.a`
    &:hover {
        cursor: pointer;
        text-decoration: underline;
    }
`

export default function(props) {

        let tabs = ["For You", "Top Rated", "New TaskMasters"];

        let navigate = useNavigate();

        let [arrowDirection,setArrowDirection] = useState<string>("down");


        let [isLoginPopupVisible, setLoginPopupVisibility] = useState<boolean>(false);

        let { username, setUsername } = React.useContext(UserContext);
        const { unviewedApplicationCount, setUnviewedApplicationCount } = React.useContext(ApplicationBadgeContext);

        // Use the notifications hook
        const { notifications, unreadCount, markAsRead, lastNotification } = useNotifications(username);

        const [isTaskMaster, setIsTaskMaster] = useState<boolean>(false);
        const {
            categories: catalogCategories,
            loading: categoriesLoading,
            error: categoriesError,
            refresh: refreshCategories,
        } = useCategoryCatalog();

        useEffect(() => {
            if (!username) { setIsTaskMaster(false); return; }
            TaskMasterServices.getMyTaskMaster()
                .then(tm => setIsTaskMaster(tm != null))
                .catch(() => setIsTaskMaster(false));
        }, [username]);

        // Simulated wallet balance (see the payment saga spec / WalletSimulationPaymentGateway),
        // shown in the account dropdown so the user knows how much they have available to spend.
        // Fetched on every dropdown open (rather than once on mount) so the balance reflects
        // payments made since the header was first rendered, without requiring a page refresh.
        const [walletBalance, setWalletBalance] = useState<number | null>(null);

        const refreshWalletBalance = () => {
            if (!username) { setWalletBalance(null); return; }
            WalletServices.getBalance(username)
                .then(wallet => setWalletBalance(wallet ? wallet.balance : null))
                .catch(() => setWalletBalance(null));
        };

        useEffect(() => {
            setWalletBalance(null);
        }, [username]);

        // Increment badge in real-time when a new application arrives via SSE
        useEffect(() => {
            if (lastNotification?.type === 'TASKMASTER_APPLICATION_SUBMITTED') {
                setUnviewedApplicationCount(unviewedApplicationCount + 1);
            }
        }, [lastNotification]);

        const showLoginPopup = function():void {
            setLoginPopupVisibility(true);
        }

        let [language, setLanguage] = React.useState("English");
        const languages = ["English", "Spanish", "Chinese", "French", "German"];
        const ModalWithLogin = Modal(Login);

        return (
            <Fragment>
                <header className="site-header">
                    <StyledNav className="navbar">
                        <ul className="left-nav">                           
                            <li><a className="contact"> <i className="envelope icon"></i> Contact us </a></li>
                            <li><a className="help"> <i className="info circle icon"/>  Help</a></li>
                        </ul>


                        <ul className="right-nav">                           
                            <li> <a className="order_status"> <i className="compass icon"/>Order Status </a></li>
                            <li> <a> <i className="heart outline icon"/> Wishlist </a></li>
                            
                            {/* Notification Bell - always visible */}
                            {username && (
                                <li>
                                    <NotificationBell 
                                        notifications={notifications}
                                        unreadCount={unreadCount}
                                        onMarkAsRead={markAsRead}
                                    />
                                </li>
                            )}
                            
                            <li>

                                {
                                    username == null
                                    ?
                                        <SignInOrJoinPopUp showLoginPopup={showLoginPopup}/>
                                    :
                                    <Popup trigger={<a> <i className="user icon"></i> {username} </a>} hoverable onOpen={refreshWalletBalance}>                                        
                                         <Menu vertical className="borderless" 
                                                style={{
                                                    border: "none",
                                                    boxShadow: "none"
                                                }}
                                            >
                                            <Menu.Item
                                                name='profile'                                             
                                                >
                                                 <StyledLinkHovered onClick={() => navigate('/profile')}> My Profile </StyledLinkHovered>                                       
                                            </Menu.Item>

                                            {walletBalance != null && (
                                                <Menu.Item name='wallet-balance' disabled>
                                                    <i className="dollar sign icon" /> Balance: ${walletBalance.toFixed(2)}
                                                </Menu.Item>
                                            )}

                                            {isTaskMaster && (
                                                <Menu.Item name='incoming-bookings'>
                                                    <StyledLinkHovered onClick={() => navigate('/bookings/incoming')}>
                                                        <i className="calendar alternate icon" /> Booking Requests
                                                    </StyledLinkHovered>
                                                </Menu.Item>
                                            )}

                                            {isTaskMaster && (
                                                <Menu.Item name='incoming-negotiations'>
                                                    <StyledLinkHovered as={Link} to='/negotiations/incoming'>
                                                        <i className="inbox icon" /> Negotiation Requests
                                                    </StyledLinkHovered>
                                                </Menu.Item>
                                            )}

                                            {isTaskMaster && (
                                                <Menu.Item name='my-calendar'>
                                                    <StyledLinkHovered onClick={() => navigate('/my-calendar')}>
                                                        <i className="calendar outline icon" /> My Calendar
                                                    </StyledLinkHovered>
                                                </Menu.Item>
                                            )}

                                            {username === 'admin' && (
                                                <Menu.Item name='new-taskmaster'>
                                                    <StyledLinkHovered onClick={() => navigate('/admin/new-taskmaster')}>
                                                        <i className="user plus icon" /> Add TaskMaster
                                                    </StyledLinkHovered>
                                                </Menu.Item>
                                            )}

                                            {username === 'admin' && (
                                                <Menu.Item name='applications'>
                                                    <StyledLinkHovered onClick={() => navigate('/admin/applications')}>
                                                        <i className="tasks icon" /> Applications
                                                        {unviewedApplicationCount > 0 && (
                                                            <Label circular color='red' size='mini' style={{ marginLeft: '6px' }}>
                                                                {unviewedApplicationCount}
                                                            </Label>
                                                        )}
                                                    </StyledLinkHovered>
                                                </Menu.Item>
                                            )}

                                            {username === 'admin' && (
                                                <Menu.Item name='categories'>
                                                    <StyledLinkHovered onClick={() => navigate('/admin/categories')}>
                                                        <i className="tags icon" /> Categories
                                                    </StyledLinkHovered>
                                                </Menu.Item>
                                            )}

                                            <Menu.Item
                                                name='logout'                                                                                              
                                                >                                               
                                                <StyledLinkHovered 
                                                    onClick={
                                                        () => {
                                                            setUsername(null);
                                                            navigate('/');
                                                        }
                                                    }> 
                                                    Log out 
                                                </StyledLinkHovered>
                                            </Menu.Item>
                                         </Menu>
                                    </Popup>                               
                                }
                            </li>
                        </ul>
                    </StyledNav>
                    <div className="search-area">
                        <StyledCenteredDiv>
                            <Link to="/" className="logo"> <i className="users icon"></i> TaskMaster Hub </Link>
                        </StyledCenteredDiv>
                        <div className="search-form">
                            <span className="search-dropdown">
                            <select>
                                <option>All Services</option>
                                <option>Home Repair</option>
                                <option>Personal Services</option>
                            </select>
                            </span>


                            <input className="search-input" type="text" name="search_input" placeholder="Search for services..."/>
                            <button>Search</button>
                        </div>                        
                    </div>
                    <StyledNav className="cart-bar">
                        <ul style={{paddingLeft:"0px"}}>
                            <li className="categories-dropdown"  onMouseLeave={() => setArrowDirection("down")}>
                                <div onMouseEnter={() => {
                                    setArrowDirection("up");
                                    refreshCategories();
                                }}>
                                    Browse by service <i className={`angle ${arrowDirection} icon`}/>
                                </div>

                                        <ul>
                                            <li><a>Popular Services</a></li>
                                            {categoriesLoading && <li><span>Loading services...</span></li>}
                                            {!categoriesLoading && categoriesError && (
                                                <li><span>Services unavailable</span></li>
                                            )}
                                            {!categoriesLoading && !categoriesError && catalogCategories.length === 0 && (
                                                <li><span>No services available</span></li>
                                            )}
                                            {!categoriesLoading && !categoriesError && catalogCategories.map(category => (
                                                <li key={category.id}>
                                                    <a data-category-id={category.id}>{category.displayName}</a>
                                                </li>
                                            ))}
                                        </ul>
                            </li>
                            <li> Top Rated </li>
                            <li> Near Me </li>
                            <li>
                                {username && username !== 'admin' && !isTaskMaster
                                    ? <Link to="/apply">Apply for TaskMaster</Link>
                                    : <span title={isTaskMaster ? "You're already a TaskMaster" : undefined} style={isTaskMaster ? { color: '#a19f9d', cursor: 'not-allowed' } : undefined}>Apply for TaskMaster</span>
                                }
                            </li>
                            <li> Best Value </li>
                        </ul>                    
                    </StyledNav>
                </header>


                {
                    isLoginPopupVisible &&  <ModalWithLogin
                        callback={({username}) => {
                            setUsername(username);
                            setLoginPopupVisibility(false);
                            navigate("/");
                        }}
                    />
                }

            </Fragment>
        );

}


function SignInOrJoinPopUp({ showLoginPopup }) : React.JSX.Element {
    return (
        <Popup 
            hoverable
            trigger={<a><i className="user icon"/>Sign In/Join</a>}
            on={["click","hover"]}
            content={
                <div style={{display:"flex", justifyContent:"center", alignItems:"center", flexDirection:"column"}}>
                    <Button style={{marginBottom:"5px"}} onClick={showLoginPopup}> Sign In </Button>
                    <div>
                        New Customer ? 
                        <Link to="/register"  style={{cursor:"pointer", marginLeft:"1em"}}>                           
                            Click here                          
                        </Link>
                    </div>
                </div>
            }
            >
        </Popup>
    );
}